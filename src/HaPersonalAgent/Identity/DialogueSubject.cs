namespace HaPersonalAgent.Identity;

/// <summary>
/// Что: subject — стабильный идентификатор ЧЕЛОВЕКА, с которым агент ведёт диалог.
/// Зачем: HPA-059. До этого память скоупилась ключом вида web:{uuid}:{uuid}, где uuid жил в localStorage
/// браузера — то есть личностью фактически была вкладка. Другой браузер, другой origin (homeassistant.local
/// vs IP vs Nabu Casa), инкогнито или переустановка приложения давали новый ключ и «пустую память», хотя
/// данные лежали в базе целыми. Subject привязывает память к пользователю Home Assistant, а Telegram
/// подключается к тому же subject через привязку, поэтому оба канала — одна сессия.
/// Как: строковый идентификатор с префиксом источника (ha: / tg: / local:), нормализованный и безопасный
/// для использования внутри storage key.
/// </summary>
public static class DialogueSubject
{
    /// <summary>Префикс subject'а, полученного от Home Assistant (заголовок X-Remote-User-Id за Ingress).</summary>
    public const string HomeAssistantPrefix = "ha";

    /// <summary>Префикс subject'а непривязанного Telegram-пользователя: он получает СВОЮ память, а не чужую.</summary>
    public const string TelegramPrefix = "tg";

    /// <summary>Subject для запроса без опознанного пользователя: прямой доступ на порт мимо HA Ingress.</summary>
    public const string Local = "local:default";

    /// <summary>Subject пользователя Home Assistant по его user id.</summary>
    public static string ForHomeAssistantUser(string homeAssistantUserId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(homeAssistantUserId);

        return $"{HomeAssistantPrefix}:{Sanitize(homeAssistantUserId)}";
    }

    /// <summary>Subject Telegram-пользователя, который не привязан ни к одному пользователю Home Assistant.</summary>
    public static string ForTelegramUser(long telegramUserId) =>
        $"{TelegramPrefix}:{telegramUserId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Убирает разделитель ключа и пробелы, чтобы subject нельзя было склеить с соседним сегментом
    /// storage key и получить коллизию памяти между двумя людьми.
    /// </summary>
    private static string Sanitize(string value) =>
        value.Trim().Replace(":", "_", StringComparison.Ordinal);
}
