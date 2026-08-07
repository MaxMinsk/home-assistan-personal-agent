namespace HaPersonalAgent.Dialogue;

/// <summary>
/// Что: transport-agnostic ссылка на диалог пользователя с агентом.
/// Зачем: Telegram, Web UI и другие adapters должны использовать одну модель диалога и памяти, не изобретая свои ключи хранения.
/// Как: adapter передает transport, conversation id, participant id и subject. HPA-059: ключ памяти строится
/// от SUBJECT (человека), а transport/conversationId остаются описанием КАНАЛА и продолжают писаться
/// отдельными колонками в raw_events, поэтому по журналу по-прежнему видно, откуда пришла реплика.
/// </summary>
public sealed record DialogueConversation(
    string Transport,
    string ConversationId,
    string ParticipantId,
    string Subject)
{
    public static DialogueConversation Create(
        string transport,
        string conversationId,
        string participantId,
        string subject)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transport);
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(participantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);

        return new DialogueConversation(
            transport.Trim(),
            conversationId.Trim(),
            participantId.Trim(),
            subject.Trim());
    }
}
