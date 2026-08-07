using System.Collections.Concurrent;
using HaPersonalAgent.Dialogue;
using HaPersonalAgent.Storage;
using Microsoft.Extensions.Logging;

namespace HaPersonalAgent.Identity;

/// <summary>
/// Что: одноразовый перенос истории со старых conversation_key на новый subject-ключ.
/// Зачем: HPA-059 меняет схему ключа с "{transport}:{conversationId}:{participantId}" на "user:{subject}".
/// Без переноса вся накопленная память (окно диалога и, что важнее, rolling summary) осталась бы лежать в
/// базе недостижимой — то есть выглядела бы ровно как тот «сброс после апдейта», ради которого всё и затевалось.
/// Как: ленивая проверка при первом обращении к subject'у в этом процессе. Если под новым ключом уже есть
/// данные — не трогаем ничего. Если нет — ищем legacy-ключи и усыновляем САМЫЙ АКТИВНЫЙ (по последнему
/// сообщению); остальные оставляем на месте и пишем в лог, чтобы решение было видно, а не молчаливо.
/// Идемпотентно: после первого же переноса под новым ключом появляются данные, и повторные вызовы — no-op.
/// </summary>
public sealed class ConversationIdentityAdopter
{
    private readonly AgentStateRepository _repository;
    private readonly ILogger<ConversationIdentityAdopter> _logger;
    private readonly ConcurrentDictionary<string, bool> _checkedKeys = new(StringComparer.Ordinal);

    public ConversationIdentityAdopter(
        AgentStateRepository repository,
        ILogger<ConversationIdentityAdopter> logger)
    {
        ArgumentNullException.ThrowIfNull(repository);

        _repository = repository;
        _logger = logger;
    }

    /// <summary>
    /// Гарантирует, что subject-ключ унаследовал legacy-историю, если та есть, а он пуст.
    /// Никогда не бросает наружу: провал миграции не должен ломать ход диалога.
    /// </summary>
    public async Task EnsureAdoptedAsync(string conversationKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);

        if (!_checkedKeys.TryAdd(conversationKey, true))
        {
            return;
        }

        try
        {
            await AdoptAsync(conversationKey, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Разрешаем повторную попытку на следующем ходе: ключ мог оказаться занят конкурентной записью.
            _checkedKeys.TryRemove(conversationKey, out _);
            _logger.LogWarning(
                exception,
                "Conversation identity adoption failed for {ConversationKey}; continuing with an empty conversation.",
                conversationKey);
        }
    }

    private async Task AdoptAsync(string conversationKey, CancellationToken cancellationToken)
    {
        var activity = await _repository.GetConversationKeyActivityAsync(cancellationToken);

        var target = activity.FirstOrDefault(item =>
            string.Equals(item.ConversationKey, conversationKey, StringComparison.Ordinal));
        if (target is not null)
        {
            // Под новым ключом уже есть память — усыновлять нечего, иначе мы бы затёрли живой разговор.
            return;
        }

        var legacyKeys = activity
            .Where(item => !item.ConversationKey.StartsWith(DialogueConversationKey.SubjectKeyPrefix, StringComparison.Ordinal))
            .ToList();
        if (legacyKeys.Count == 0)
        {
            return;
        }

        // Активность уже отсортирована по последнему сообщению: берём самый живой разговор.
        var adopted = legacyKeys[0];
        var movedMessages = await _repository.RenameConversationKeyAsync(
            adopted.ConversationKey,
            conversationKey,
            cancellationToken);

        if (legacyKeys.Count > 1)
        {
            _logger.LogWarning(
                "Conversation identity adoption for {ConversationKey} found {LegacyCount} legacy conversations; adopted the most recent one ({AdoptedKey}) and left behind: {LeftBehindKeys}. Their history stays in the database but is no longer reachable from chat.",
                conversationKey,
                legacyKeys.Count,
                adopted.ConversationKey,
                string.Join(", ", legacyKeys.Skip(1).Select(item => item.ConversationKey)));
        }

        _logger.LogInformation(
            "Conversation identity adoption moved {MovedMessages} messages from legacy key {AdoptedKey} to {ConversationKey}.",
            movedMessages,
            adopted.ConversationKey,
            conversationKey);
    }
}
