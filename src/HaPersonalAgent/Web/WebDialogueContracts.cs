namespace HaPersonalAgent.Web;

/// <summary>
/// Что: тело запроса одного хода диалога через веб-API (turn/stream).
/// Зачем: SPA и другие HTTP-клиенты должны передавать текст хода, не зная про внутренние типы DialogueService.
/// Как: HPA-059 — личность берётся сервером из заголовка HA Ingress, поэтому conversationId и participantId
/// БОЛЬШЕ НЕ определяют память: conversationId остался необязательной меткой канала для журнала событий,
/// participantId не используется. Обязателен только text; profile выбирает режим (tool/deep/chat).
/// </summary>
public sealed record DialogueTurnRequest(
    string? ConversationId,
    string? ParticipantId,
    string? Text,
    string? Profile);

/// <summary>
/// Что: ответ на ход диалога через веб-API.
/// Зачем: клиенту нужен текст ответа, correlation id для трассировки и флаг сконфигурированности runtime, без provider-specific типов.
/// Как: проекция AgentRuntimeResponse в безопасный JSON без секретов и health-деталей.
/// </summary>
public sealed record DialogueTurnResponse(
    string Text,
    string CorrelationId,
    bool IsConfigured);

/// <summary>
/// Что: тело запроса на сброс контекста веб-диалога.
/// Зачем: UI-кнопка "очистить контекст" должна работать через общий dialogue-контракт так же, как Telegram /resetContext.
/// Как: адресует диалог по conversationId (+ опциональный participantId), остальное делает DialogueService.ResetAsync.
/// </summary>
public sealed record DialogueResetRequest(
    string? ConversationId,
    string? ParticipantId);

/// <summary>
/// Что: результат операции сброса контекста веб-диалога.
/// Зачем: клиенту достаточно подтверждения, что сброс выполнен.
/// Как: простой флаг ok=true при успешном ResetAsync.
/// </summary>
public sealed record DialogueResetResponse(bool Ok);

/// <summary>
/// Что: одно сообщение истории диалога для восстановления ленты чата в Web UI.
/// Зачем: чтобы после перезагрузки страницы (в т.ч. после апдейта add-on) чат показывал прошлый разговор, а не выглядел «забытым».
/// Как: role = user|assistant, text и время создания; проекция AgentConversationMessage.
/// </summary>
public sealed record DialogueHistoryMessage(
    string Role,
    string Text,
    string CreatedUtc);

/// <summary>
/// Что: persisted summary диалога для вкладки "Память" в Web UI.
/// Зачем: UI показывает свёрнутую долговременную память чата (текст + версию), не раскрывая внутренние типы хранилища.
/// Как: проекция ConversationSummaryMemory; при отсутствии summary present=false, остальные поля пустые.
/// </summary>
public sealed record DialogueSummaryResponse(
    bool Present,
    string? Summary,
    int Version,
    string? UpdatedUtc,
    long SourceLastMessageId);

/// <summary>
/// Что: кто ведёт диалог по версии Home Assistant.
/// Зачем: HPA-059 — память скоупится по subject'у из заголовка Ingress, и владельцу нужно видеть свой HA
/// user id, чтобы вписать его в telegram_user_links и свести Telegram с вебом в одну сессию.
/// Как: subject — вычисленный ключ личности; homeAssistantUserId/displayName приходят из заголовков Ingress
/// (имя НЕ гарантировано); isHomeAssistantUser=false означает прямой доступ мимо Ingress и общий локальный subject.
/// </summary>
/// <summary>
/// Что: одна сохранённая версия persisted summary для вкладки «Память».
/// Зачем: HPA-060 — владелец должен видеть, что менялось в долгой памяти, и знать, на какую версию откатиться.
/// Как: проекция ConversationSummaryVersion; reason — причина пересборки (missing/threshold/topic-shift/manual/rollback).
/// </summary>
public sealed record DialogueSummaryVersionItem(
    int Version,
    string Summary,
    long SourceLastMessageId,
    string? Reason,
    string CreatedUtc);

/// <summary>
/// Что: тело запроса на откат persisted summary.
/// Зачем: HPA-060 — испорченную неудачной свёрткой долгую память нужно чинить прицельно, а не полным сбросом контекста.
/// Как: version — номер целевой версии; 0 или пропуск означает «на предыдущую».
/// </summary>
public sealed record DialogueSummaryRollbackRequest(
    string? ConversationId,
    int Version);

/// <summary>
/// Что: результат отката persisted summary.
/// Зачем: UI показывает, получилось ли, и какая версия теперь актуальна.
/// Как: ok + человекочитаемое сообщение + новая версия (0, если ничего не изменилось).
/// </summary>
public sealed record DialogueSummaryRollbackResponse(
    bool Ok,
    string Message,
    int Version);

public sealed record DialogueIdentityResponse(
    string Subject,
    string? HomeAssistantUserId,
    string? DisplayName,
    bool IsHomeAssistantUser);
