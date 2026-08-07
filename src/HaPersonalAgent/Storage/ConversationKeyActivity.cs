namespace HaPersonalAgent.Storage;

/// <summary>
/// Что: сводка активности по одному conversation_key.
/// Зачем: HPA-059 — чтобы миграция на subject-ключи могла выбрать из нескольких legacy-разговоров самый
/// живой, а не первый попавшийся: у человека могло накопиться по разговору на каждый браузер.
/// Как: ключ, id последнего сообщения (0, если сообщений нет, но есть summary) и число сообщений.
/// </summary>
public sealed record ConversationKeyActivity(
    string ConversationKey,
    long LastMessageId,
    int MessageCount);
