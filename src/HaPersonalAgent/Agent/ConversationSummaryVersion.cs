namespace HaPersonalAgent.Agent;

/// <summary>
/// Что: одна историческая версия persisted summary.
/// Зачем: HPA-060 — до этого summary была ОДНОЙ перезаписываемой строкой, поэтому одна неудачная свёртка
/// необратимо стирала всю накопленную долгую память: ни диффа, ни отката, ни ответа на вопрос «что агент
/// забыл на прошлой неделе». Слияние рекурсивное (new = merge(old, tail)), так что ошибка ещё и переносится
/// во все последующие версии.
/// Как: append-only запись на каждое изменение текста summary — версия, до какого сообщения она собрана,
/// причина пересборки и время. Хранится последние K версий.
/// </summary>
public sealed record ConversationSummaryVersion(
    long Id,
    string ConversationKey,
    string Summary,
    int SummaryVersion,
    long SourceLastMessageId,
    string? RefreshReason,
    DateTimeOffset CreatedAtUtc);
