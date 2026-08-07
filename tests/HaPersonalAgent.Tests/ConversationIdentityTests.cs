using HaPersonalAgent.Agent;
using HaPersonalAgent.Configuration;
using HaPersonalAgent.Dialogue;
using HaPersonalAgent.Identity;
using HaPersonalAgent.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HaPersonalAgent.Tests;

/// <summary>
/// Что: тесты слоя идентичности диалога (HPA-059).
/// Зачем: до этого личностью фактически была вкладка браузера — uuid из localStorage. Смена браузера,
/// origin'а или режим инкогнито выглядели как «агент всё забыл», хотя данные лежали в базе целыми.
/// Как: проверяет разбор привязки Telegram↔Home Assistant, правила вычисления subject'а и одноразовый
/// перенос истории со старых ключей на новый subject-ключ.
/// </summary>
public class ConversationIdentityTests
{
    [Fact]
    public void Link_map_parses_pairs_and_ignores_garbage()
    {
        var links = TelegramUserLinkMap.Parse("123:abc, 456 : def ;\n789:ghi, мусор, 111:, :222");

        Assert.Equal(3, links.Count);
        Assert.True(links.TryGetHomeAssistantUserId(123, out var first));
        Assert.Equal("abc", first);
        Assert.True(links.TryGetHomeAssistantUserId(456, out var second));
        Assert.Equal("def", second);
        Assert.True(links.TryGetHomeAssistantUserId(789, out _));
        // Некорректная настройка не должна ронять старт: неполные пары просто отбрасываются.
        Assert.False(links.TryGetHomeAssistantUserId(111, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Link_map_is_empty_for_blank_configuration(string? raw)
    {
        Assert.Equal(0, TelegramUserLinkMap.Parse(raw).Count);
    }

    [Fact]
    public void Web_subject_comes_from_the_home_assistant_user()
    {
        Assert.Equal("ha:user-7", DialogueSubjectResolver.ResolveWebSubject("user-7"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Web_subject_falls_back_to_local_without_the_ingress_header(string? header)
    {
        // Прямой доступ на проброшенный порт: заголовка нет, доступ закрыт api-токеном.
        Assert.Equal(DialogueSubject.Local, DialogueSubjectResolver.ResolveWebSubject(header));
    }

    [Fact]
    public void Linked_telegram_user_shares_the_home_assistant_subject()
    {
        var links = TelegramUserLinkMap.Parse("100:user-7");

        Assert.Equal("ha:user-7", DialogueSubjectResolver.ResolveTelegramSubject(100, links));
    }

    [Fact]
    public void Unlinked_telegram_user_gets_its_own_subject()
    {
        var links = TelegramUserLinkMap.Parse("100:user-7");

        // Посторонний в боте не должен читать и дополнять чужую память.
        Assert.Equal("tg:101", DialogueSubjectResolver.ResolveTelegramSubject(101, links));
    }

    [Fact]
    public void Subject_cannot_be_forged_into_another_persons_key_through_the_separator()
    {
        var spoofed = DialogueConversationKey.Create(
            DialogueConversation.Create("web", "tab", "s", DialogueSubject.ForHomeAssistantUser("a:b")));
        var honest = DialogueConversationKey.Create(
            DialogueConversation.Create("web", "tab", "s", DialogueSubject.ForHomeAssistantUser("a")));

        Assert.NotEqual(honest, spoofed);
    }

    [Fact]
    public async Task Adoption_moves_legacy_history_onto_the_subject_key()
    {
        var databasePath = CreateTemporaryDatabasePath();

        try
        {
            var repository = CreateRepository(databasePath);
            const string legacyKey = "web:6f1a-uuid:6f1a-uuid";
            const string subjectKey = "user:ha_user-7";

            await SeedConversationAsync(repository, legacyKey, "старая история");
            var adopter = new ConversationIdentityAdopter(repository, NullLogger<ConversationIdentityAdopter>.Instance);

            await adopter.EnsureAdoptedAsync(subjectKey, CancellationToken.None);

            var adopted = await repository.GetConversationMessagesAsync(subjectKey, 10, CancellationToken.None);
            var legacy = await repository.GetConversationMessagesAsync(legacyKey, 10, CancellationToken.None);
            var summary = await repository.GetConversationSummaryAsync(subjectKey, CancellationToken.None);
            var rawEvents = await repository.GetRawEventsAsync(subjectKey, 10, CancellationToken.None);

            Assert.Equal(new[] { "старая история" }, adopted.Select(message => message.Text));
            Assert.Empty(legacy);
            Assert.NotNull(summary);
            Assert.Equal("накопленная долгая память", summary.Summary);
            Assert.Single(rawEvents);
        }
        finally
        {
            DeleteTemporaryDatabaseDirectory(databasePath);
        }
    }

    [Fact]
    public async Task Adoption_never_overwrites_a_conversation_that_already_has_memory()
    {
        var databasePath = CreateTemporaryDatabasePath();

        try
        {
            var repository = CreateRepository(databasePath);
            const string legacyKey = "web:old-uuid:old-uuid";
            const string subjectKey = "user:ha_user-7";

            await SeedConversationAsync(repository, legacyKey, "старая история");
            await SeedConversationAsync(repository, subjectKey, "живой разговор");
            var adopter = new ConversationIdentityAdopter(repository, NullLogger<ConversationIdentityAdopter>.Instance);

            await adopter.EnsureAdoptedAsync(subjectKey, CancellationToken.None);

            var current = await repository.GetConversationMessagesAsync(subjectKey, 10, CancellationToken.None);
            var legacy = await repository.GetConversationMessagesAsync(legacyKey, 10, CancellationToken.None);

            Assert.Equal(new[] { "живой разговор" }, current.Select(message => message.Text));
            Assert.Equal(new[] { "старая история" }, legacy.Select(message => message.Text));
        }
        finally
        {
            DeleteTemporaryDatabaseDirectory(databasePath);
        }
    }

    [Fact]
    public async Task Adoption_picks_the_most_recent_legacy_conversation_and_leaves_the_rest()
    {
        var databasePath = CreateTemporaryDatabasePath();

        try
        {
            var repository = CreateRepository(databasePath);
            await SeedConversationAsync(repository, "web:laptop:laptop", "старый браузер");
            await SeedConversationAsync(repository, "web:phone:phone", "свежий браузер");
            var adopter = new ConversationIdentityAdopter(repository, NullLogger<ConversationIdentityAdopter>.Instance);

            await adopter.EnsureAdoptedAsync("user:ha_user-7", CancellationToken.None);

            var adopted = await repository.GetConversationMessagesAsync("user:ha_user-7", 10, CancellationToken.None);
            var leftBehind = await repository.GetConversationMessagesAsync("web:laptop:laptop", 10, CancellationToken.None);

            Assert.Equal(new[] { "свежий браузер" }, adopted.Select(message => message.Text));
            Assert.Equal(new[] { "старый браузер" }, leftBehind.Select(message => message.Text));
        }
        finally
        {
            DeleteTemporaryDatabaseDirectory(databasePath);
        }
    }

    [Fact]
    public async Task Adoption_is_idempotent_and_a_no_op_without_legacy_history()
    {
        var databasePath = CreateTemporaryDatabasePath();

        try
        {
            var repository = CreateRepository(databasePath);
            const string subjectKey = "user:ha_user-7";
            var adopter = new ConversationIdentityAdopter(repository, NullLogger<ConversationIdentityAdopter>.Instance);

            await adopter.EnsureAdoptedAsync(subjectKey, CancellationToken.None);
            await SeedConversationAsync(repository, "web:late-uuid:late-uuid", "появилось позже");
            // Повторный вызов в том же процессе уже не должен ничего трогать: ключ проверен один раз.
            await adopter.EnsureAdoptedAsync(subjectKey, CancellationToken.None);

            var adopted = await repository.GetConversationMessagesAsync(subjectKey, 10, CancellationToken.None);

            Assert.Empty(adopted);
        }
        finally
        {
            DeleteTemporaryDatabaseDirectory(databasePath);
        }
    }

    private static async Task SeedConversationAsync(
        AgentStateRepository repository,
        string conversationKey,
        string messageText)
    {
        await repository.AppendConversationMessagesAsync(
            conversationKey,
            new[] { new AgentConversationMessage(AgentConversationRole.User, messageText, DateTimeOffset.UtcNow) },
            CancellationToken.None);
        var latestMessageId = await repository.GetLatestConversationMessageIdAsync(conversationKey, CancellationToken.None);
        await repository.UpsertConversationSummaryAsync(
            new ConversationSummaryMemory(
                conversationKey,
                "накопленная долгая память",
                DateTimeOffset.UtcNow,
                latestMessageId!.Value,
                SummaryVersion: 2),
            CancellationToken.None);
        await repository.AppendRawEventsAsync(
            new[]
            {
                RawEventEntry.Create(
                    conversationKey,
                    "web",
                    "channel",
                    "participant",
                    DialogueRawEventKinds.UserMessage,
                    messageText),
            },
            CancellationToken.None);
    }

    private static AgentStateRepository CreateRepository(string databasePath) =>
        new(new SqliteConnectionFactory(Options.Create(new AgentOptions { StateDatabasePath = databasePath })));

    private static string CreateTemporaryDatabasePath() =>
        Path.Combine(
            Path.GetTempPath(),
            "ha-personal-agent-tests",
            Guid.NewGuid().ToString("N"),
            "state.sqlite");

    private static void DeleteTemporaryDatabaseDirectory(string databasePath)
    {
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
