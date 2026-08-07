namespace HaPersonalAgent.Configuration;

/// <summary>
/// Что: настройки Telegram bot интеграции.
/// Зачем: Telegram gateway должен знать bot token, allowlist пользователей и привязку к пользователям Home Assistant.
/// Как: token хранится строкой, allowlist биндится в массив long, UserLinks задаёт привязку личности (HPA-059),
/// а UX-параметры задают preview reasoning при длинных ответах.
/// </summary>
public sealed class TelegramOptions
{
    public const string SectionName = "Telegram";

    public string BotToken { get; set; } = string.Empty;

    public long[] AllowedUserIds { get; set; } = Array.Empty<long>();

    /// <summary>
    /// Привязка Telegram-пользователей к пользователям Home Assistant: "tgUserId:haUserId" через запятую.
    /// HPA-059: только так бот понимает, что пишет тот же человек, что и в веб-панели, и их память — одна.
    /// Пусто = каждый Telegram-пользователь получает собственную память.
    /// </summary>
    public string UserLinks { get; set; } = string.Empty;

    public bool ReasoningPreviewEnabled { get; set; }

    public int ReasoningPreviewDelaySeconds { get; set; } = 7;
}
