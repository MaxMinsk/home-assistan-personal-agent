using System.Globalization;

namespace HaPersonalAgent.Identity;

/// <summary>
/// Что: разбор настройки telegram_user_links — привязки Telegram-пользователей к пользователям Home Assistant.
/// Зачем: HPA-059. Веб знает, кто ты, из заголовка HA Ingress, а Telegram — нет: у бота есть только его
/// собственный user id. Без явной привязки два канала невозможно свести в одну сессию памяти.
/// Как: строка вида "123456789:a1b2c3, 987654321:d4e5f6" (пары через запятую/точку с запятой/перевод строки,
/// внутри пары — двоеточие). Некорректные пары игнорируются, а не роняют старт: неверная настройка не должна
/// лишать агента работоспособности, максимум — оставит Telegram-пользователя с собственным subject.
/// </summary>
public sealed class TelegramUserLinkMap
{
    private static readonly char[] PairSeparators = [',', ';', '\n', '\r'];

    private readonly IReadOnlyDictionary<long, string> _links;

    private TelegramUserLinkMap(IReadOnlyDictionary<long, string> links)
    {
        _links = links;
    }

    /// <summary>Пустая карта: ни одной привязки не настроено.</summary>
    public static TelegramUserLinkMap Empty { get; } = new(new Dictionary<long, string>());

    /// <summary>Сколько корректных привязок распозналось (для логов и диагностики).</summary>
    public int Count => _links.Count;

    public static TelegramUserLinkMap Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Empty;
        }

        var links = new Dictionary<long, string>();
        foreach (var pair in raw.Split(PairSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // Только ПЕРВОЕ двоеточие разделяет пару: user id пользователя HA сам двоеточий не содержит,
            // но так разбор остаётся предсказуемым, даже если кто-то вставит туда лишний символ.
            var separatorIndex = pair.IndexOf(':', StringComparison.Ordinal);
            if (separatorIndex <= 0 || separatorIndex == pair.Length - 1)
            {
                continue;
            }

            var telegramPart = pair[..separatorIndex].Trim();
            var homeAssistantUserId = pair[(separatorIndex + 1)..].Trim();
            if (homeAssistantUserId.Length == 0
                || !long.TryParse(telegramPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var telegramUserId))
            {
                continue;
            }

            // Дубль по одному Telegram id — выигрывает последняя запись: правка в конце строки очевиднее для владельца.
            links[telegramUserId] = homeAssistantUserId;
        }

        return links.Count == 0 ? Empty : new TelegramUserLinkMap(links);
    }

    /// <summary>Возвращает user id Home Assistant, к которому привязан этот Telegram-пользователь.</summary>
    public bool TryGetHomeAssistantUserId(long telegramUserId, out string homeAssistantUserId)
    {
        if (_links.TryGetValue(telegramUserId, out var value))
        {
            homeAssistantUserId = value;
            return true;
        }

        homeAssistantUserId = string.Empty;
        return false;
    }
}
