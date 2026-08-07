namespace HaPersonalAgent.Identity;

/// <summary>
/// Что: определение subject'а (человека) по данным конкретного транспорта.
/// Зачем: HPA-059 — обе точки входа должны сходиться к одному идентификатору, иначе Telegram и веб так и
/// останутся двумя изолированными памятями.
/// Как: чистые статические функции без состояния, чтобы правило идентичности можно было проверить тестами
/// без поднятия хоста. Веб берёт пользователя из заголовка HA Ingress; Telegram — из привязки, а без неё
/// получает собственный subject и НЕ попадает в чужую память.
/// Ссылка: Home Assistant Ingress передаёт add-on'у X-Remote-User-Id / X-Remote-User-Name /
/// X-Remote-User-Display-Name. Гарантирован только Id: username есть лишь у провайдера homeassistant,
/// поэтому имя используется исключительно для отображения.
/// </summary>
public static class DialogueSubjectResolver
{
    /// <summary>Заголовок HA Ingress с user id текущего пользователя Home Assistant.</summary>
    public const string HomeAssistantUserIdHeader = "X-Remote-User-Id";

    /// <summary>Заголовок HA Ingress с username; НЕ гарантирован — только для отображения.</summary>
    public const string HomeAssistantUserNameHeader = "X-Remote-User-Name";

    /// <summary>Заголовок HA Ingress с отображаемым именем; НЕ гарантирован — только для отображения.</summary>
    public const string HomeAssistantDisplayNameHeader = "X-Remote-User-Display-Name";

    /// <summary>
    /// Subject для веб-запроса. За Ingress пользователь уже аутентифицирован Home Assistant, поэтому
    /// заголовку можно доверять. При прямом доступе на проброшенный порт заголовка нет — там доступ
    /// закрыт api-токеном, и все такие запросы сводятся к одному локальному subject'у.
    /// </summary>
    public static string ResolveWebSubject(string? homeAssistantUserId) =>
        string.IsNullOrWhiteSpace(homeAssistantUserId)
            ? DialogueSubject.Local
            : DialogueSubject.ForHomeAssistantUser(homeAssistantUserId);

    /// <summary>
    /// Subject для Telegram-пользователя: если он привязан к пользователю Home Assistant — тот же subject,
    /// что и в вебе (одна сессия). Без привязки — собственный subject, чтобы посторонний в боте не читал
    /// и не дополнял чужую память.
    /// </summary>
    public static string ResolveTelegramSubject(long telegramUserId, TelegramUserLinkMap links)
    {
        ArgumentNullException.ThrowIfNull(links);

        return links.TryGetHomeAssistantUserId(telegramUserId, out var homeAssistantUserId)
            ? DialogueSubject.ForHomeAssistantUser(homeAssistantUserId)
            : DialogueSubject.ForTelegramUser(telegramUserId);
    }
}
