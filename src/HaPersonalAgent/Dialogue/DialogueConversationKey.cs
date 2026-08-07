namespace HaPersonalAgent.Dialogue;

/// <summary>
/// Что: единое место генерации storage key для диалога.
/// Зачем: adapters не должны знать формат ключа в SQLite, иначе Web UI и Telegram начнут дублировать memory logic.
/// Как: HPA-059 — ключ строится от SUBJECT (человека), а не от транспорта и client-side идентификатора.
/// Раньше это было "{transport}:{conversationId}:{participantId}", из-за чего веб-память жила в localStorage
/// браузера, а Telegram и веб были двумя изолированными памятями. Теперь оба канала одного человека
/// сходятся в один ключ "user:{subject}".
/// </summary>
public static class DialogueConversationKey
{
    /// <summary>Префикс ключа новой (subject-based) схемы — по нему же отличаем его от legacy-ключей.</summary>
    public const string SubjectKeyPrefix = "user:";

    private const string Separator = ":";
    private const string EscapedSeparator = "_";

    public static string Create(DialogueConversation conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        return SubjectKeyPrefix + Normalize(conversation.Subject);
    }

    /// <summary>
    /// Ключ старой схемы. Нужен только миграции: по нему ищем историю, накопленную до HPA-059,
    /// чтобы перенести её на subject-ключ, а не бросить недостижимой в базе.
    /// </summary>
    public static string CreateLegacy(string transport, string conversationId, string participantId) =>
        string.Join(
            Separator,
            Normalize(transport),
            Normalize(conversationId),
            Normalize(participantId));

    private static string Normalize(string value) =>
        value.Trim().Replace(Separator, EscapedSeparator, StringComparison.Ordinal);
}
