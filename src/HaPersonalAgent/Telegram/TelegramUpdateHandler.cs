using HaPersonalAgent.Agent;
using HaPersonalAgent.Configuration;
using HaPersonalAgent.Confirmation;
using HaPersonalAgent.Dialogue;
using HaPersonalAgent.HomeAssistant;
using HaPersonalAgent.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text;
using System.Text.RegularExpressions;
using Telegram.Bot.Types;

namespace HaPersonalAgent.Telegram;

/// <summary>
/// Что: обработчик одного Telegram update.
/// Зачем: long polling gateway должен оставаться транспортным циклом, а команды, allowlist и agent invocation жить в тестируемом классе.
/// Как: проверяет автора по allowlist, маршрутизирует команды включая approve/reject, а обычный текст передает в transport-agnostic DialogueService.
/// </summary>
public sealed class TelegramUpdateHandler
{
    private const int MaxTelegramMessageLength = 4096;
    private const int MaxRawEventPayloadPreviewLength = 180;
    private const int DefaultRawEventLimit = 10;
    private const int MaxRawEventLimit = 25;
    private const int MaxReasoningPreviewLength = 1_500;

    /// <summary>Превью версии summary в списке /summaryVersions: до 10 версий по ~3 КБ в чат не влезут (HPA-060).</summary>
    private const int MaxSummaryVersionPreviewLength = 160;
    private const string ConfirmationCallbackApprovePrefix = "confirm:approve:";
    private const string ConfirmationCallbackRejectPrefix = "confirm:reject:";
    private const string TelegramTransportName = "telegram";
    private static readonly TimeSpan TypingIndicatorInterval = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ReasoningPreviewEditInterval = TimeSpan.FromSeconds(2);
    private static readonly Regex ApproveCommandRegex = new(
        "/approve\\s+([A-Za-z0-9_-]{6,64})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex RejectCommandRegex = new(
        "/reject\\s+([A-Za-z0-9_-]{6,64})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly DialogueService _dialogueService;
    private readonly IHomeAssistantMcpClient _homeAssistantMcpClient;
    private readonly IConfirmationService? _confirmationService;
    private readonly Autonomous.AutonomousAgentService? _autonomousAgentService;
    private readonly Autonomous.IAutonomousAgentRepository? _autonomousAgentRepository;
    private readonly AgentStatusTool _statusTool;
    private readonly IAgentRuntime _agentRuntime;
    private readonly AgentExecutionResolver _executionResolver;
    private readonly LlmExecutionPlanner _executionPlanner;
    private readonly IOptions<LlmOptions> _llmOptions;
    private readonly ILogger<TelegramUpdateHandler> _logger;

    public TelegramUpdateHandler(
        DialogueService dialogueService,
        IHomeAssistantMcpClient homeAssistantMcpClient,
        AgentStatusTool statusTool,
        IAgentRuntime agentRuntime,
        AgentExecutionResolver executionResolver,
        LlmExecutionPlanner executionPlanner,
        IOptions<LlmOptions> llmOptions,
        ILogger<TelegramUpdateHandler> logger,
        IConfirmationService? confirmationService = null,
        Autonomous.AutonomousAgentService? autonomousAgentService = null,
        Autonomous.IAutonomousAgentRepository? autonomousAgentRepository = null)
    {
        _autonomousAgentService = autonomousAgentService;
        _autonomousAgentRepository = autonomousAgentRepository;
        _dialogueService = dialogueService;
        _homeAssistantMcpClient = homeAssistantMcpClient;
        _statusTool = statusTool;
        _agentRuntime = agentRuntime;
        _executionResolver = executionResolver;
        _executionPlanner = executionPlanner;
        _llmOptions = llmOptions;
        _logger = logger;
        _confirmationService = confirmationService;
    }

    public async Task HandleAsync(
        ITelegramBotClientAdapter client,
        Update update,
        TelegramOptions telegramOptions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(telegramOptions);

        if (update.CallbackQuery is { From: not null } callbackQuery)
        {
            await HandleCallbackQueryAsync(
                client,
                update.Id,
                callbackQuery,
                telegramOptions,
                cancellationToken);
            return;
        }

        var message = update.Message;
        if (message?.From is null || string.IsNullOrWhiteSpace(message.Text))
        {
            return;
        }

        var userId = message.From.Id;
        var chatId = message.Chat.Id;
        var text = message.Text.Trim();
        _logger.LogInformation(
            "Telegram update {TelegramUpdateId} received from user {TelegramUserId} in chat {TelegramChatId}; text length {TextLength}.",
            update.Id,
            userId,
            chatId,
            text.Length);

        if (!IsAllowed(telegramOptions, userId))
        {
            _logger.LogWarning(
                "Ignoring Telegram update {TelegramUpdateId} from non-allowlisted user {TelegramUserId}",
                update.Id,
                userId);
            return;
        }

        var conversation = CreateConversation(chatId, userId, telegramOptions);

        // HPA-064: без этой строки невозможно понять, почему Telegram не сошёлся с веб-панелью в одну
        // сессию: в логе не было видно ни резолвнутого subject'а, ни того, сработала ли привязка.
        // IsLinked=false при непустой настройке означает, что в telegram_user_links нет ЭТОГО user id.
        _logger.LogInformation(
            "Telegram update {TelegramUpdateId} resolved identity: user {TelegramUserId} -> subject {Subject} (linked {IsLinked}, configured links {ConfiguredLinkCount}), conversation key {ConversationKey}.",
            update.Id,
            userId,
            conversation.Subject,
            conversation.Subject.StartsWith($"{DialogueSubject.HomeAssistantPrefix}:", StringComparison.Ordinal),
            TelegramUserLinkMap.Parse(telegramOptions.UserLinks).Count,
            DialogueConversationKey.Create(conversation));

        // HPA-032: reply на бриф автономного агента — это ответ АГЕНТУ, а не реплика в общий диалог.
        // Он кладётся в очередь агента и осознанно НЕ запускает его: попадёт в контекст следующего планового запуска.
        if (!text.StartsWith('/')
            && message.ReplyToMessage is { } repliedTo
            && await TryHandleAutonomousAgentReplyAsync(client, chatId, repliedTo.Id, text, cancellationToken))
        {
            return;
        }

        if (IsCommand(text, "/agents"))
        {
            await HandleListAgentsCommandAsync(client, chatId, cancellationToken);
            return;
        }

        if (TryReadCommandArgument(text, "/runAgent", out var runAgentId))
        {
            await HandleRunAgentCommandAsync(client, chatId, runAgentId, cancellationToken);
            return;
        }

        if (IsCommand(text, "/start"))
        {
            _logger.LogInformation(
                "Telegram update {TelegramUpdateId} routed to /start command.",
                update.Id);
            await client.SendMessageAsync(
                chatId,
                "Привет. Пиши обычным текстом, я отвечу через агента. /think <вопрос> включает глубокое рассуждение (инструменты при этом доступны). /status покажет статус, /routerProbe <текст> покажет как роутер классифицирует запрос, /resetContext очистит контекст этого чата, /showSummary покажет persisted summary, /refreshSummary принудительно пересоберет persisted summary, /showRawEvents [N] покажет последние сырые события памяти. Для действий с подтверждением можно нажать кнопки Подтвердить/Отклонить, а также доступны команды /approve <id> и /reject <id>.",
                cancellationToken);
            return;
        }

        if (IsCommand(text, "/status"))
        {
            _logger.LogInformation(
                "Telegram update {TelegramUpdateId} routed to /status command.",
                update.Id);
            await client.SendMessageAsync(
                chatId,
                await FormatStatusAsync(conversation, cancellationToken),
                cancellationToken);
            return;
        }

        if (IsCommand(text, "/resetContext"))
        {
            _logger.LogInformation(
                "Telegram update {TelegramUpdateId} routed to /resetContext command for conversation {ConversationKey}.",
                update.Id,
                DialogueConversationKey.Create(conversation));
            await _dialogueService.ResetAsync(conversation, cancellationToken);
            await client.SendMessageAsync(
                chatId,
                "Контекст этого чата очищен.",
                cancellationToken);
            return;
        }

        if (IsCommand(text, "/showSummary"))
        {
            _logger.LogInformation(
                "Telegram update {TelegramUpdateId} routed to /showSummary command for conversation {ConversationKey}.",
                update.Id,
                DialogueConversationKey.Create(conversation));
            await HandleShowSummaryCommandAsync(
                client,
                chatId,
                conversation,
                cancellationToken);
            return;
        }

        if (TryReadCommandArgument(text, "/showRawEvents", out var rawEventsLimitArgument))
        {
            _logger.LogInformation(
                "Telegram update {TelegramUpdateId} routed to /showRawEvents command for conversation {ConversationKey}.",
                update.Id,
                DialogueConversationKey.Create(conversation));
            await HandleShowRawEventsCommandAsync(
                client,
                chatId,
                conversation,
                rawEventsLimitArgument,
                cancellationToken);
            return;
        }

        if (TryReadCommandArgument(text, "/routerProbe", out var routerProbeMessage))
        {
            _logger.LogInformation(
                "Telegram update {TelegramUpdateId} routed to /routerProbe command for conversation {ConversationKey}.",
                update.Id,
                DialogueConversationKey.Create(conversation));
            await HandleRouterProbeCommandAsync(
                client,
                chatId,
                conversation,
                routerProbeMessage,
                cancellationToken);
            return;
        }

        if (IsCommand(text, "/refreshSummary"))
        {
            _logger.LogInformation(
                "Telegram update {TelegramUpdateId} routed to /refreshSummary command for conversation {ConversationKey}.",
                update.Id,
                DialogueConversationKey.Create(conversation));
            await HandleRefreshSummaryCommandAsync(
                client,
                update.Id,
                chatId,
                conversation,
                cancellationToken);
            return;
        }

        // HPA-060: история версий summary и откат — лечение испорченной свёрткой долгой памяти без полного сброса.
        if (IsCommand(text, "/summaryVersions"))
        {
            await HandleSummaryVersionsCommandAsync(client, chatId, conversation, cancellationToken);
            return;
        }

        if (TryReadCommandArgument(text, "/rollbackSummary", out var rollbackVersionArgument))
        {
            await HandleRollbackSummaryCommandAsync(
                client,
                chatId,
                conversation,
                rollbackVersionArgument,
                cancellationToken);
            return;
        }

        if (TryReadCommandArgument(text, "/approve", out var approveActionId))
        {
            _logger.LogInformation(
                "Telegram update {TelegramUpdateId} routed to /approve command with action id {ConfirmationId}.",
                update.Id,
                approveActionId);
            await HandleConfirmationCommandAsync(
                client,
                chatId,
                conversation,
                approveActionId,
                approve: true,
                cancellationToken);
            return;
        }

        if (TryReadCommandArgument(text, "/reject", out var rejectActionId))
        {
            _logger.LogInformation(
                "Telegram update {TelegramUpdateId} routed to /reject command with action id {ConfirmationId}.",
                update.Id,
                rejectActionId);
            await HandleConfirmationCommandAsync(
                client,
                chatId,
                conversation,
                rejectActionId,
                approve: false,
                cancellationToken);
            return;
        }

        if (TryReadCommandArgument(text, "/think", out var deepReasoningText))
        {
            if (string.IsNullOrWhiteSpace(deepReasoningText))
            {
                _logger.LogInformation(
                    "Telegram update {TelegramUpdateId} routed to /think command without payload.",
                    update.Id);
                await client.SendMessageAsync(
                    chatId,
                    "Укажи вопрос: /think <вопрос>. Это режим глубокого рассуждения; инструменты (память, Home Assistant) в нём доступны.",
                    cancellationToken);
                return;
            }

            _logger.LogInformation(
                "Telegram update {TelegramUpdateId} routed to deep reasoning profile; text length {TextLength}.",
                update.Id,
                deepReasoningText.Length);
            await HandleAgentMessageAsync(
                client,
                update.Id,
                chatId,
                conversation,
                deepReasoningText,
                telegramOptions,
                LlmExecutionProfile.DeepReasoning,
                cancellationToken);
            return;
        }

        _logger.LogInformation(
            "Telegram update {TelegramUpdateId} routed to tool-enabled profile; text length {TextLength}.",
            update.Id,
            text.Length);
        await HandleAgentMessageAsync(
            client,
            update.Id,
            chatId,
            conversation,
            text,
            telegramOptions,
            LlmExecutionProfile.ToolEnabled,
            cancellationToken);
    }

    private async Task HandleCallbackQueryAsync(
        ITelegramBotClientAdapter client,
        int updateId,
        CallbackQuery callbackQuery,
        TelegramOptions telegramOptions,
        CancellationToken cancellationToken)
    {
        var userId = callbackQuery.From.Id;
        var callbackData = callbackQuery.Data?.Trim();
        _logger.LogInformation(
            "Telegram callback query {TelegramUpdateId}/{CallbackQueryId} received from user {TelegramUserId}; data '{CallbackData}'.",
            updateId,
            callbackQuery.Id,
            userId,
            callbackData ?? "<empty>");

        if (!IsAllowed(telegramOptions, userId))
        {
            _logger.LogWarning(
                "Ignoring Telegram callback query {CallbackQueryId} from non-allowlisted user {TelegramUserId}.",
                callbackQuery.Id,
                userId);
            await client.AnswerCallbackQueryAsync(
                callbackQuery.Id,
                "Недостаточно прав для этого действия.",
                showAlert: true,
                cancellationToken);
            return;
        }

        if (callbackQuery.Message?.Chat is null)
        {
            await client.AnswerCallbackQueryAsync(
                callbackQuery.Id,
                "Не удалось определить чат для подтверждения.",
                showAlert: true,
                cancellationToken);
            return;
        }

        // HPA-038: кнопки брифа автономного агента (Отложить / Не актуально).
        if (callbackData is not null
            && (callbackData.StartsWith(TelegramAutonomousAgentNotifier.SnoozeCallbackPrefix, StringComparison.Ordinal)
                || callbackData.StartsWith(TelegramAutonomousAgentNotifier.DismissCallbackPrefix, StringComparison.Ordinal)))
        {
            await HandleAgentBriefCallbackAsync(client, callbackQuery, callbackData, cancellationToken);
            return;
        }

        // HPA-035: кнопки предложенных действий автономного агента (Одобрить / Отклонить). Одобрение идёт по id
        // подтверждения — участник-владелец резолвится из него самого, поэтому чат-инициатор не обязан совпадать.
        if (callbackData is not null
            && (callbackData.StartsWith(TelegramAutonomousAgentNotifier.ApproveActionCallbackPrefix, StringComparison.Ordinal)
                || callbackData.StartsWith(TelegramAutonomousAgentNotifier.RejectActionCallbackPrefix, StringComparison.Ordinal)))
        {
            await HandleAgentActionCallbackAsync(client, callbackQuery, callbackData, cancellationToken);
            return;
        }

        if (!TryParseConfirmationCallbackData(callbackData, out var actionId, out var approve))
        {
            await client.AnswerCallbackQueryAsync(
                callbackQuery.Id,
                "Неизвестное действие кнопки.",
                showAlert: true,
                cancellationToken);
            return;
        }

        await client.AnswerCallbackQueryAsync(
            callbackQuery.Id,
            approve ? "Подтверждаю действие..." : "Отклоняю действие...",
            showAlert: false,
            cancellationToken);

        var chatId = callbackQuery.Message.Chat.Id;
        try
        {
            await client.ClearInlineKeyboardAsync(
                chatId,
                callbackQuery.Message.Id,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogDebug(
                exception,
                "Failed to clear inline keyboard for callback query {CallbackQueryId} in chat {TelegramChatId}.",
                callbackQuery.Id,
                chatId);
        }

        var conversation = CreateConversation(chatId, userId, telegramOptions);
        await HandleConfirmationCommandAsync(
            client,
            chatId,
            conversation,
            actionId,
            approve,
            cancellationToken);
    }

    /// <summary>
    /// Пытается интерпретировать сообщение как ответ на бриф автономного агента.
    /// Возвращает true, если ответ распознан и поставлен в очередь агента (в общий диалог он тогда не попадает).
    /// </summary>
    private async Task<bool> TryHandleAutonomousAgentReplyAsync(
        ITelegramBotClientAdapter client,
        long chatId,
        int repliedToMessageId,
        string text,
        CancellationToken cancellationToken)
    {
        if (_autonomousAgentRepository is null || _autonomousAgentService is null)
        {
            return false;
        }

        var messageId = repliedToMessageId.ToString(System.Globalization.CultureInfo.InvariantCulture);

        IReadOnlyList<Autonomous.AutonomousReplyAnchorMatch> matches;
        try
        {
            // HPA-057: сначала полная карта reply-якорей (любое сообщение брифа/дайджеста → прогон)…
            matches = await _autonomousAgentRepository.FindReplyAnchorsAsync(chatId, messageId, cancellationToken);
            if (matches.Count == 0)
            {
                // …затем легаси-путь: запуски до появления таблицы якорей знают только delivered_message_id.
                var legacyRun = await _autonomousAgentRepository.FindRunByDeliveredMessageAsync(messageId, cancellationToken);
                if (legacyRun is not null)
                {
                    matches = new[] { new Autonomous.AutonomousReplyAnchorMatch(legacyRun.Id, legacyRun.AgentId) };
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogDebug(
                exception,
                "Failed to resolve an autonomous agent brief for replied message {RepliedMessageId}.",
                repliedToMessageId);
            return false;
        }

        if (matches.Count == 0)
        {
            // Реплай на обычное сообщение — пусть его обработает обычный диалог.
            return false;
        }

        var distinctAgentIds = matches
            .Select(match => match.AgentId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (distinctAgentIds.Count > 1)
        {
            // HPA-057: ответ прилетел на ОБЩИЙ обзор дайджеста — по нему нельзя понять адресата. Осознанно НЕ отдаём
            // его в интерактивный диалог (иначе агент ответит не на то), а просим ответить реплаем на нужный блок.
            await SendDigestReplyDisambiguationAsync(client, chatId, distinctAgentIds, cancellationToken);
            return true;
        }

        var target = matches[0];
        var entry = await _autonomousAgentService.RecordReplyAsync(
            target.AgentId,
            text,
            Autonomous.AutonomousAgentReplySource.Telegram,
            target.RunId,
            cancellationToken);
        if (entry is null)
        {
            await client.SendMessageAsync(
                chatId,
                "Этот агент уже удалён, ответ сохранять некуда.",
                cancellationToken);
            return true;
        }

        var agent = await _autonomousAgentService.GetAsync(target.AgentId, cancellationToken);
        var nextRunText = agent?.NextRunUtc is { } nextRun
            ? $" Учту при следующем запуске ({nextRun:yyyy-MM-dd HH:mm} UTC)."
            : " Учту при следующем запуске.";

        await client.SendMessageAsync(
            chatId,
            $"Принял ответ для агента «{agent?.Name ?? target.AgentId}».{nextRunText}",
            cancellationToken);

        _logger.LogInformation(
            "Queued a Telegram reply for autonomous agent {AgentId} from run {RunId}; the agent was NOT started immediately by design.",
            target.AgentId,
            target.RunId);

        return true;
    }

    /// <summary>
    /// HPA-057: reply прилетел на общий обзор дайджеста — адресат неоднозначен. Просим ответить реплаем на сообщение
    /// с вопросами конкретного агента (у каждого агента в дайджесте оно своё), чтобы ответ доехал точно, а не в диалог.
    /// </summary>
    private async Task SendDigestReplyDisambiguationAsync(
        ITelegramBotClientAdapter client,
        long chatId,
        IReadOnlyList<string> agentIds,
        CancellationToken cancellationToken)
    {
        var names = new List<string>();
        foreach (var agentId in agentIds)
        {
            var agent = await _autonomousAgentService!.GetAsync(agentId, cancellationToken);
            names.Add($"«{agent?.Name ?? agentId}»");
        }

        await client.SendMessageAsync(
            chatId,
            $"Это общий дайджест нескольких агентов ({string.Join(", ", names)}). "
                + "Чтобы ответ ушёл нужному, ответь реплаем на сообщение «❓ Вопросы агента …» именно того агента.",
            cancellationToken);
    }

    private async Task HandleListAgentsCommandAsync(
        ITelegramBotClientAdapter client,
        long chatId,
        CancellationToken cancellationToken)
    {
        if (_autonomousAgentService is null)
        {
            await client.SendMessageAsync(chatId, "Подсистема автономных агентов недоступна.", cancellationToken);
            return;
        }

        var agents = await _autonomousAgentService.ListAsync(cancellationToken);
        if (agents.Count == 0)
        {
            await client.SendMessageAsync(
                chatId,
                "Автономных агентов пока нет. Создай их в панели Personal Agent.",
                cancellationToken);
            return;
        }

        var lines = new List<string> { $"Автономные агенты ({agents.Count}):", string.Empty };
        foreach (var agent in agents)
        {
            var status = agent.Status == Autonomous.AutonomousAgentStatus.Active ? "активен" : "на паузе";
            var nextRun = agent.NextRunUtc is { } next
                ? next.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) + " UTC"
                : "—";
            lines.Add($"• {agent.Name} — {status}, расписание {agent.ScheduleKind}, следующий запуск {nextRun}");
            lines.Add($"  id: {agent.Id}");
        }

        lines.Add(string.Empty);
        lines.Add("Запустить сейчас: /runAgent <id>");

        await client.SendMessageAsync(
            chatId,
            NormalizeTelegramText(string.Join(Environment.NewLine, lines)),
            cancellationToken);
    }

    private async Task HandleRunAgentCommandAsync(
        ITelegramBotClientAdapter client,
        long chatId,
        string? agentId,
        CancellationToken cancellationToken)
    {
        if (_autonomousAgentService is null)
        {
            await client.SendMessageAsync(chatId, "Подсистема автономных агентов недоступна.", cancellationToken);
            return;
        }

        if (string.IsNullOrWhiteSpace(agentId))
        {
            await client.SendMessageAsync(chatId, "Укажи id агента: /runAgent <id>. Список — /agents.", cancellationToken);
            return;
        }

        var requested = await _autonomousAgentService.RequestRunNowAsync(agentId, cancellationToken);
        await client.SendMessageAsync(
            chatId,
            requested
                ? "Принято: агент проснётся в ближайшую минуту, сводка придёт сюда."
                : $"Агент с id {agentId} не найден. Список — /agents.",
            cancellationToken);
    }

    private async Task HandleAgentBriefCallbackAsync(
        ITelegramBotClientAdapter client,
        CallbackQuery callbackQuery,
        string callbackData,
        CancellationToken cancellationToken)
    {
        var isDismiss = callbackData.StartsWith(TelegramAutonomousAgentNotifier.DismissCallbackPrefix, StringComparison.Ordinal);
        var prefix = isDismiss
            ? TelegramAutonomousAgentNotifier.DismissCallbackPrefix
            : TelegramAutonomousAgentNotifier.SnoozeCallbackPrefix;
        var runId = callbackData[prefix.Length..].Trim();
        var chatId = callbackQuery.Message!.Chat.Id;

        await client.AnswerCallbackQueryAsync(
            callbackQuery.Id,
            isDismiss ? "Снимаю эту ветку..." : "Откладываю...",
            showAlert: false,
            cancellationToken);

        // Кнопки одноразовые — убираем клавиатуру, чтобы по ней нельзя было нажать повторно.
        try
        {
            await client.ClearInlineKeyboardAsync(chatId, callbackQuery.Message.Id, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogDebug(exception, "Failed to clear brief keyboard for run {RunId}.", runId);
        }

        if (_autonomousAgentService is null || _autonomousAgentRepository is null || string.IsNullOrWhiteSpace(runId))
        {
            return;
        }

        var run = await _autonomousAgentRepository.GetRunAsync(runId, cancellationToken);
        if (run is null)
        {
            await client.SendMessageAsync(chatId, "Этот бриф уже неактуален.", cancellationToken);
            return;
        }

        if (isDismiss)
        {
            var agent = await _autonomousAgentService.DismissBriefThreadsAsync(
                run.AgentId,
                run.Id,
                Autonomous.AutonomousAgentReplySource.Telegram,
                cancellationToken);
            await client.SendMessageAsync(
                chatId,
                agent is null
                    ? "Агент уже удалён."
                    : $"Понял, снял эти вопросы у агента «{agent.Name}» — больше не буду их поднимать.",
                cancellationToken);
        }
        else
        {
            // «Отложить» — мягкий перенос: ничего не меняем, вопросы просто дождутся следующего планового запуска.
            var agent = await _autonomousAgentService.GetAsync(run.AgentId, cancellationToken);
            var nextRun = agent?.NextRunUtc is { } next
                ? $" Вопросы подниму снова в следующем запуске ({next:yyyy-MM-dd HH:mm} UTC)."
                : " Вопросы подниму снова в следующем запуске.";
            await client.SendMessageAsync(chatId, $"Отложено.{nextRun}", cancellationToken);
        }
    }

    /// <summary>
    /// HPA-035: обрабатывает нажатие Одобрить/Отклонить под предложенным действием автономного агента.
    /// Пользователь уже прошёл allowlist выше; одобрение идёт по id подтверждения (участник резолвится из него самого).
    /// </summary>
    private async Task HandleAgentActionCallbackAsync(
        ITelegramBotClientAdapter client,
        CallbackQuery callbackQuery,
        string callbackData,
        CancellationToken cancellationToken)
    {
        var approve = callbackData.StartsWith(
            TelegramAutonomousAgentNotifier.ApproveActionCallbackPrefix,
            StringComparison.Ordinal);
        var prefix = approve
            ? TelegramAutonomousAgentNotifier.ApproveActionCallbackPrefix
            : TelegramAutonomousAgentNotifier.RejectActionCallbackPrefix;
        var confirmationId = callbackData[prefix.Length..].Trim();
        var chatId = callbackQuery.Message!.Chat.Id;

        if (_confirmationService is null || string.IsNullOrWhiteSpace(confirmationId))
        {
            await client.AnswerCallbackQueryAsync(
                callbackQuery.Id,
                "Не удалось обработать действие.",
                showAlert: true,
                cancellationToken);
            return;
        }

        await client.AnswerCallbackQueryAsync(
            callbackQuery.Id,
            approve ? "Одобряю действие..." : "Отклоняю действие...",
            showAlert: false,
            cancellationToken);

        // Кнопки одноразовые — убираем клавиатуру, чтобы нельзя было нажать повторно.
        try
        {
            await client.ClearInlineKeyboardAsync(chatId, callbackQuery.Message.Id, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogDebug(exception, "Failed to clear action keyboard for confirmation {ConfirmationId}.", confirmationId);
        }

        var result = approve
            ? await _confirmationService.ApproveByConfirmationIdAsync(confirmationId, cancellationToken)
            : await _confirmationService.RejectByConfirmationIdAsync(confirmationId, cancellationToken);

        await client.SendMessageAsync(chatId, result.Message, cancellationToken);
    }

    private async Task HandleConfirmationCommandAsync(
        ITelegramBotClientAdapter client,
        long chatId,
        DialogueConversation conversation,
        string? actionId,
        bool approve,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(actionId))
        {
            await client.SendMessageAsync(
                chatId,
                approve
                    ? "Укажи id действия: /approve <id>."
                    : "Укажи id действия: /reject <id>.",
                cancellationToken);
            return;
        }

        if (_confirmationService is null)
        {
            await client.SendMessageAsync(
                chatId,
                "Confirmation service сейчас недоступен.",
                cancellationToken);
            return;
        }

        var result = approve
            ? await _confirmationService.ApproveAsync(conversation, actionId, cancellationToken)
            : await _confirmationService.RejectAsync(conversation, actionId, cancellationToken);
        _logger.LogInformation(
            "Confirmation command {Command} for action {ConfirmationId} completed with outcome {Outcome} and success {IsSuccess}.",
            approve ? "/approve" : "/reject",
            actionId,
            result.Outcome,
            result.IsSuccess);

        await client.SendMessageAsync(
            chatId,
            NormalizeTelegramText(result.Message),
            cancellationToken);
    }

    private async Task HandleShowSummaryCommandAsync(
        ITelegramBotClientAdapter client,
        long chatId,
        DialogueConversation conversation,
        CancellationToken cancellationToken)
    {
        var summary = await _dialogueService.GetPersistedSummaryAsync(conversation, cancellationToken);
        if (summary is null)
        {
            await client.SendMessageAsync(
                chatId,
                "Persisted summary для этого чата пока отсутствует.",
                cancellationToken);
            return;
        }

        var response = FormatPersistedSummary(summary);
        await client.SendMessageAsync(
            chatId,
            NormalizeTelegramText(response),
            cancellationToken);
    }

    private async Task HandleRefreshSummaryCommandAsync(
        ITelegramBotClientAdapter client,
        int updateId,
        long chatId,
        DialogueConversation conversation,
        CancellationToken cancellationToken)
    {
        var result = await ExecuteWithTypingIndicatorAsync(
            client,
            chatId,
            ct => _dialogueService.RefreshPersistedSummaryAsync(
                conversation,
                correlationId: $"telegram-{updateId}-refresh-summary",
                ct),
            cancellationToken);
        var response = result.Summary is null
            ? result.Message
            : string.Join(
                Environment.NewLine,
                result.Message,
                string.Empty,
                FormatPersistedSummary(result.Summary));
        await client.SendMessageAsync(
            chatId,
            NormalizeTelegramText(response),
            cancellationToken);
    }

    /// <summary>
    /// HPA-060: показывает историю версий persisted summary — что и когда менялось в долгой памяти.
    /// Тексты версий целиком в чат не льём: их может быть до 10 по ~3 КБ, поэтому отдаём заголовки с превью.
    /// </summary>
    private async Task HandleSummaryVersionsCommandAsync(
        ITelegramBotClientAdapter client,
        long chatId,
        DialogueConversation conversation,
        CancellationToken cancellationToken)
    {
        var versions = await _dialogueService.GetSummaryVersionsAsync(
            conversation,
            DialogueService.MaxSummaryVersionHistory,
            cancellationToken);
        if (versions.Count == 0)
        {
            await client.SendMessageAsync(
                chatId,
                "История версий summary пуста.",
                cancellationToken);
            return;
        }

        var builder = new StringBuilder();
        builder.Append("Версии summary (свежие сверху), всего ").Append(versions.Count).AppendLine(":");
        foreach (var version in versions)
        {
            builder
                .Append("v").Append(version.SummaryVersion)
                .Append(" — ").Append(version.CreatedAtUtc.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture))
                .Append(" UTC, причина: ").Append(version.RefreshReason ?? "n/a")
                .Append(", ").Append(version.Summary.Length).AppendLine(" симв.");
            builder.Append("  ").AppendLine(NormalizeSingleLine(version.Summary, MaxSummaryVersionPreviewLength));
        }

        builder.AppendLine();
        builder.Append("Откат: /rollbackSummary <версия> (или /rollbackSummary 0 — на предыдущую).");

        await client.SendMessageAsync(
            chatId,
            NormalizeTelegramText(builder.ToString()),
            cancellationToken);
    }

    /// <summary>
    /// HPA-060: откат persisted summary на сохранённую версию. Откат идёт вперёд — текст выбранной версии
    /// становится новой версией, поэтому и его самого можно откатить.
    /// </summary>
    private async Task HandleRollbackSummaryCommandAsync(
        ITelegramBotClientAdapter client,
        long chatId,
        DialogueConversation conversation,
        string? versionArgument,
        CancellationToken cancellationToken)
    {
        // Без аргумента и с мусором вместо числа откатываем на предыдущую версию: это самый частый случай.
        _ = int.TryParse(
            versionArgument?.Trim(),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var targetVersion);

        var result = await _dialogueService.RollbackPersistedSummaryAsync(
            conversation,
            targetVersion,
            cancellationToken);
        var response = result.IsUpdated && result.Summary is not null
            ? string.Join(
                Environment.NewLine,
                result.Message,
                string.Empty,
                FormatPersistedSummary(result.Summary))
            : result.Message;

        await client.SendMessageAsync(
            chatId,
            NormalizeTelegramText(response),
            cancellationToken);
    }

    private async Task HandleShowRawEventsCommandAsync(
        ITelegramBotClientAdapter client,
        long chatId,
        DialogueConversation conversation,
        string? limitArgument,
        CancellationToken cancellationToken)
    {
        var rawEventLimit = ParseRawEventLimit(limitArgument);
        var rawEvents = await _dialogueService.GetRawEventsAsync(
            conversation,
            rawEventLimit,
            cancellationToken);

        if (rawEvents.Count == 0)
        {
            await client.SendMessageAsync(
                chatId,
                "Raw events для этого чата пока отсутствуют.",
                cancellationToken);
            return;
        }

        var lines = new List<string>
        {
            $"Raw events: последние {rawEvents.Count} (из запрошенных {rawEventLimit})",
        };

        foreach (var rawEvent in rawEvents)
        {
            var details = $"#{rawEvent.Id} {rawEvent.CreatedAtUtc:O} {rawEvent.EventKind}";
            if (!string.IsNullOrWhiteSpace(rawEvent.SourceId))
            {
                details += $" source={rawEvent.SourceId}";
            }

            if (!string.IsNullOrWhiteSpace(rawEvent.CorrelationId))
            {
                details += $" correlation={rawEvent.CorrelationId}";
            }

            lines.Add(details);
            lines.Add($"  {FormatRawEventPayload(rawEvent.Payload)}");
        }

        await client.SendMessageAsync(
            chatId,
            NormalizeTelegramText(string.Join(Environment.NewLine, lines)),
            cancellationToken);
    }

    private async Task HandleRouterProbeCommandAsync(
        ITelegramBotClientAdapter client,
        long chatId,
        DialogueConversation conversation,
        string? probeMessage,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(probeMessage))
        {
            await client.SendMessageAsync(
                chatId,
                "Укажи текст для анализа роутера: /routerProbe <текст>.",
                cancellationToken);
            return;
        }

        var runtimeContext = await _dialogueService.BuildRoutingProbeContextAsync(
            conversation,
            probeMessage,
            LlmExecutionProfile.ToolEnabled,
            cancellationToken);
        var decision = _executionResolver.Resolve(
            _llmOptions.Value,
            runtimeContext,
            probeMessage);
        var response = string.Join(
            Environment.NewLine,
            "Router probe (без вызова LLM):",
            $"Message: {NormalizeSingleLine(probeMessage, 280)}",
            $"Router: mode {decision.RoutingDecision.RouterMode}, applied {decision.RoutingDecision.IsApplied}",
            $"Intent: {decision.RoutingDecision.IntentClass}",
            $"Context profile: candidate {decision.RoutingDecision.ContextProfile}, effective {decision.EffectiveContextProfile}",
            $"Context blocker: {decision.RoutingDecision.ContextProfileBlockerReason ?? "none"}",
            $"Model: target {decision.RoutingDecision.ModelTarget}, selected {decision.SelectedModel}",
            $"Reasoning: target {decision.RoutingDecision.ReasoningTarget}, override {decision.SelectedThinkingModeOverride ?? "none"}, effective {decision.SelectedPlan.EffectiveThinkingMode}",
            $"Execution profile: original {decision.OriginalContext.ExecutionProfile}, effective {decision.EffectiveContext.ExecutionProfile}",
            $"Context sizes: estimated input chars {decision.RoutingDecision.EstimatedInputChars}, history messages {decision.RoutingDecision.HistoryMessageCount}",
            $"Decision bucket: {decision.RoutingDecision.DecisionBucket}",
            $"Decision reason: {decision.RoutingDecision.Reason}");
        await client.SendMessageAsync(
            chatId,
            NormalizeTelegramText(response),
            cancellationToken);
    }

    private async Task HandleAgentMessageAsync(
        ITelegramBotClientAdapter client,
        int updateId,
        long chatId,
        DialogueConversation conversation,
        string text,
        TelegramOptions telegramOptions,
        LlmExecutionProfile executionProfile,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Dialogue request telegram-{TelegramUpdateId} started for chat {TelegramChatId} with profile {ExecutionProfile}; text length {TextLength}.",
            updateId,
            chatId,
            executionProfile,
            text.Length);
        var correlationId = $"telegram-{updateId}";
        var reasoningPreviewSession = new TelegramReasoningPreviewSession(
            client,
            chatId,
            _logger,
            telegramOptions,
            cancellationToken);
        _logger.LogInformation(
            "Dialogue request telegram-{TelegramUpdateId} reasoning preview configured: enabled {ReasoningPreviewEnabled}, delay seconds {ReasoningPreviewDelaySeconds}.",
            updateId,
            reasoningPreviewSession.IsEnabled,
            reasoningPreviewSession.DelaySeconds);
        AgentRuntimeResponse response;
        try
        {
            response = await ExecuteWithTypingIndicatorAsync(
                client,
                chatId,
                    ct => _dialogueService.SendUserMessageAsync(
                        DialogueRequest.Create(
                            conversation,
                            text,
                            correlationId: correlationId,
                            executionProfile: executionProfile,
                            onReasoningUpdate: reasoningPreviewSession.IsEnabled
                                ? reasoningPreviewSession.OnReasoningUpdateAsync
                                : null),
                    ct),
                cancellationToken);
        }
        finally
        {
            try
            {
                await reasoningPreviewSession.CompleteAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }
        _logger.LogInformation(
            "Dialogue request telegram-{TelegramUpdateId} completed for chat {TelegramChatId}; configured {IsConfigured}; response length {ResponseLength}.",
            updateId,
            chatId,
            response.IsConfigured,
            response.Text.Length);

        var normalizedResponse = NormalizeTelegramText(response.Text);
        var runtimeConfirmationId = await TryGetRuntimePendingConfirmationIdAsync(
            conversation,
            correlationId,
            cancellationToken);
        if (!string.IsNullOrWhiteSpace(runtimeConfirmationId))
        {
            var correctedResponse = NormalizeTelegramText(
                EnsureConfirmationCommands(normalizedResponse, runtimeConfirmationId));
            _logger.LogInformation(
                "Dialogue request telegram-{TelegramUpdateId} resolved pending confirmation id {ConfirmationId} from runtime scope; sending Telegram inline buttons.",
                updateId,
                runtimeConfirmationId);
            await client.SendConfirmationMessageAsync(
                chatId,
                correctedResponse,
                runtimeConfirmationId,
                cancellationToken);
            return;
        }

        if (TryExtractConfirmationPromptId(normalizedResponse, out var confirmationId)
            && !string.IsNullOrWhiteSpace(confirmationId))
        {
            _logger.LogInformation(
                "Dialogue request telegram-{TelegramUpdateId} produced confirmation prompt {ConfirmationId}; sending Telegram inline buttons.",
                updateId,
                confirmationId);
            await client.SendConfirmationMessageAsync(
                chatId,
                normalizedResponse,
                confirmationId,
                cancellationToken);
            return;
        }

        await client.SendMessageAsync(chatId, normalizedResponse, cancellationToken);
    }

    private async Task<string?> TryGetRuntimePendingConfirmationIdAsync(
        DialogueConversation conversation,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (_confirmationService is null || string.IsNullOrWhiteSpace(correlationId))
        {
            return null;
        }

        try
        {
            return await _confirmationService.GetLatestPendingConfirmationIdAsync(
                conversation,
                correlationId,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogDebug(
                exception,
                "Failed to resolve pending confirmation id for conversation {ConversationKey} and correlation {CorrelationId}.",
                DialogueConversationKey.Create(conversation),
                correlationId);
            return null;
        }
    }

    private async Task<string> FormatStatusAsync(
        DialogueConversation conversation,
        CancellationToken cancellationToken)
    {
        var status = _statusTool.GetStatus();
        var runtimeHealth = _agentRuntime.GetHealth();
        var toolEnabledPlan = _executionPlanner.CreatePlan(_llmOptions.Value, LlmExecutionProfile.ToolEnabled);
        var deepReasoningPlan = _executionPlanner.CreatePlan(_llmOptions.Value, LlmExecutionProfile.DeepReasoning);
        var mcpDiscovery = await _homeAssistantMcpClient.DiscoverAsync(cancellationToken);
        var contextSnapshot = await _dialogueService.GetContextSnapshotAsync(conversation, cancellationToken);
        var runtimeText = runtimeHealth.IsConfigured
            ? "configured"
            : $"not configured ({runtimeHealth.Reason})";
        var toolReasoningActive = IsReasoningActive(toolEnabledPlan);
        var deepReasoningActive = IsReasoningActive(deepReasoningPlan);

        return string.Join(
            Environment.NewLine,
            $"{status.ApplicationName} {status.Version}",
            $"Runtime: {runtimeText}",
            $"LLM: {runtimeHealth.Provider} / {runtimeHealth.Model} / thinking {runtimeHealth.ThinkingMode}",
            $"LLM Router: mode {status.Configuration.LlmRouterMode}, small-model {status.Configuration.LlmRouterSmallModel}, max-input-chars {status.Configuration.LlmRouterMaxInputCharsForSmall}, max-history-messages {status.Configuration.LlmRouterMaxHistoryMessagesForSmall}",
            $"LLM Router simple-path: max-input-chars {status.Configuration.LlmRouterSimpleMaxInputChars}, max-history-messages {status.Configuration.LlmRouterSimpleMaxHistoryMessages}, allow-tools {status.Configuration.LlmRouterSimpleAllowTools}",
            $"ReasoningActive(tool-enabled): {toolReasoningActive}",
            $"ReasoningPlan(tool-enabled): requested {toolEnabledPlan.RequestedThinkingMode}, effective {FormatThinkingMode(toolEnabledPlan.EffectiveThinkingMode)}, patch {toolEnabledPlan.ShouldPatchChatCompletionRequest}",
            $"ReasoningSafetyFallback(tool-enabled): {ShouldUseReasoningSafetyFallback(toolEnabledPlan)}",
            $"ReasoningActive(deep): {deepReasoningActive}",
            $"ReasoningPlan(deep): requested {deepReasoningPlan.RequestedThinkingMode}, effective {FormatThinkingMode(deepReasoningPlan.EffectiveThinkingMode)}, patch {deepReasoningPlan.ShouldPatchChatCompletionRequest}",
            $"LLM Router telemetry: decisions {status.RoutingTelemetry.DecisionsTotal} (off {status.RoutingTelemetry.DecisionsOff}, shadow {status.RoutingTelemetry.DecisionsShadow}, enforced {status.RoutingTelemetry.DecisionsEnforced}), small-target {status.RoutingTelemetry.SmallModelTargetDecisions}, fallback-to-default {status.RoutingTelemetry.FallbackToDefaultCount}",
            $"LLM Router buckets: small+disabled {status.RoutingTelemetry.BucketSmallDisabled}, default+disabled {status.RoutingTelemetry.BucketDefaultDisabled}, default+provider-default {status.RoutingTelemetry.BucketDefaultProviderDefault}, default+deep {status.RoutingTelemetry.BucketDefaultDeep}",
            $"LLM Router last: mode {status.RoutingTelemetry.LastRouterMode}, bucket {status.RoutingTelemetry.LastDecisionBucket}, model-target {status.RoutingTelemetry.LastModelTarget}, reasoning-target {status.RoutingTelemetry.LastReasoningTarget}, applied {status.RoutingTelemetry.LastApplied}, fallback {status.RoutingTelemetry.LastFallbackApplied}",
            $"LLM Router last intent/profile: intent {status.RoutingTelemetry.LastIntentClass}, context-profile {status.RoutingTelemetry.LastContextProfile}, blocker {status.RoutingTelemetry.LastContextProfileBlockerReason}",
            $"LLM Router last reason: {status.RoutingTelemetry.LastDecisionReason}",
            $"ReasoningPreview(Telegram): enabled {status.Configuration.TelegramReasoningPreviewEnabled}, delay {status.Configuration.TelegramReasoningPreviewDelaySeconds}s",
            $"Uptime: {status.Uptime}",
            $"Configuration: {status.ConfigurationMode}",
            $"HA MCP: {FormatMcpStatus(mcpDiscovery)}",
            $"Context(stored): {contextSnapshot.StoredMessageCount} messages",
            $"RawEvents(stored): {contextSnapshot.RawEventCount} events",
            $"MemoryRetrieval: mode {contextSnapshot.MemoryRetrievalMode}, before-invoke {contextSnapshot.MemoryRetrievalBeforeInvokeEnabled}, on-demand-tool {contextSnapshot.MemoryRetrievalOnDemandToolEnabled}",
            $"Context(loaded): {contextSnapshot.LoadedHistoryMessageCount} / {contextSnapshot.MaxContextMessages} messages",
            $"Context(tokens~): {contextSnapshot.EstimatedContextTokenCount} (history {contextSnapshot.EstimatedHistoryTokenCount}, summary {contextSnapshot.EstimatedPersistedSummaryTokenCount}, scaffolding {contextSnapshot.EstimatedMessageScaffoldingTokenCount}; heuristic UTF8 bytes/4)",
            $"PersistedSummary: present {contextSnapshot.PersistedSummaryPresent}, version {contextSnapshot.PersistedSummaryVersion}, length {contextSnapshot.PersistedSummaryLength}, sourceLastMessageId {contextSnapshot.PersistedSummarySourceLastMessageId}, messagesSinceSummary {contextSnapshot.MessagesSincePersistedSummary}",
            $"PersistedSummary(refresh): suggested {contextSnapshot.PersistedSummaryRefreshSuggested}, reason {contextSnapshot.PersistedSummaryRefreshReason}, threshold {contextSnapshot.PersistedSummaryRefreshThreshold} messages",
            $"PersistedSummary(quality): structured {contextSnapshot.PersistedSummaryStructuredContract}, facts {contextSnapshot.PersistedSummaryFactsCount}, conflicts {contextSnapshot.PersistedSummaryConflictsCount}, history/summary compression {contextSnapshot.PersistedSummaryHistoryToSummaryCompressionRatio:0.##}x",
            $"Telegram allowlist users: {status.Configuration.AllowedTelegramUserCount}");
    }

    private static string FormatMcpStatus(HomeAssistantMcpDiscoveryResult discovery) =>
        discovery.Status switch
        {
            HomeAssistantMcpStatus.Reachable => $"reachable ({discovery.ToolCount} tools, {discovery.PromptCount} prompts)",
            HomeAssistantMcpStatus.NotConfigured => $"not configured ({discovery.Reason})",
            HomeAssistantMcpStatus.InvalidConfiguration => $"invalid configuration ({discovery.Reason})",
            HomeAssistantMcpStatus.AuthFailed => "auth failed",
            HomeAssistantMcpStatus.IntegrationMissing => "integration missing",
            HomeAssistantMcpStatus.Unreachable => $"unreachable ({discovery.Reason})",
            _ => $"error ({discovery.Reason})",
        };

    private static bool IsAllowed(TelegramOptions telegramOptions, long userId) =>
        telegramOptions.AllowedUserIds.Contains(userId);

    /// <summary>
    /// HPA-059: диалог адресуется subject'ом (человеком). Привязанный через telegram_user_links пользователь
    /// получает тот же subject, что и в веб-панели, — Telegram и веб становятся одной сессией памяти.
    /// Непривязанный получает собственный subject и в чужую память не попадает. chatId остаётся меткой
    /// канала в raw_events, participantId = subject, чтобы подтверждения (/approve) работали из любого канала.
    /// </summary>
    private static DialogueConversation CreateConversation(
        long chatId,
        long userId,
        TelegramOptions telegramOptions)
    {
        // Разбор дешёвый (короткая строка, единицы пар), а long polling редкий — кэш тут только добавил бы
        // разделяемое изменяемое состояние без выигрыша.
        var links = TelegramUserLinkMap.Parse(telegramOptions.UserLinks);
        var subject = DialogueSubjectResolver.ResolveTelegramSubject(userId, links);

        return DialogueConversation.Create(
            TelegramTransportName,
            chatId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            subject,
            subject);
    }

    private static bool IsCommand(string text, string command)
    {
        return TryReadCommandArgument(text, command, out _);
    }

    private static bool TryReadCommandArgument(
        string text,
        string command,
        out string? argument)
    {
        var commandToken = text.Split(' ', 2, StringSplitOptions.TrimEntries)[0];
        var commandWithoutBotSuffix = commandToken.Split('@', 2, StringSplitOptions.TrimEntries)[0];

        if (!string.Equals(commandWithoutBotSuffix, command, StringComparison.OrdinalIgnoreCase))
        {
            argument = null;
            return false;
        }

        var parts = text.Split(' ', 2, StringSplitOptions.TrimEntries);
        argument = parts.Length == 2 ? parts[1].Trim() : null;
        return true;
    }

    private static bool TryParseConfirmationCallbackData(
        string? callbackData,
        out string? actionId,
        out bool approve)
    {
        if (string.IsNullOrWhiteSpace(callbackData))
        {
            actionId = null;
            approve = false;
            return false;
        }

        if (callbackData.StartsWith(ConfirmationCallbackApprovePrefix, StringComparison.Ordinal))
        {
            actionId = callbackData[ConfirmationCallbackApprovePrefix.Length..].Trim();
            approve = true;
            return !string.IsNullOrWhiteSpace(actionId);
        }

        if (callbackData.StartsWith(ConfirmationCallbackRejectPrefix, StringComparison.Ordinal))
        {
            actionId = callbackData[ConfirmationCallbackRejectPrefix.Length..].Trim();
            approve = false;
            return !string.IsNullOrWhiteSpace(actionId);
        }

        actionId = null;
        approve = false;
        return false;
    }

    private static bool TryExtractConfirmationPromptId(
        string text,
        out string? confirmationId)
    {
        confirmationId = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var approveMatch = ApproveCommandRegex.Match(text);
        var rejectMatch = RejectCommandRegex.Match(text);
        if (!approveMatch.Success && !rejectMatch.Success)
        {
            return false;
        }

        if (approveMatch.Success && rejectMatch.Success)
        {
            var approveId = approveMatch.Groups[1].Value;
            var rejectId = rejectMatch.Groups[1].Value;
            if (!string.Equals(approveId, rejectId, StringComparison.Ordinal))
            {
                return false;
            }

            confirmationId = approveId;
            return !string.IsNullOrWhiteSpace(confirmationId);
        }

        confirmationId = approveMatch.Success
            ? approveMatch.Groups[1].Value
            : rejectMatch.Groups[1].Value;
        return !string.IsNullOrWhiteSpace(confirmationId);
    }

    private static string EnsureConfirmationCommands(
        string text,
        string confirmationId)
    {
        var normalizedId = confirmationId.Trim();
        if (string.IsNullOrWhiteSpace(normalizedId))
        {
            return text;
        }

        var hasApprove = ApproveCommandRegex.IsMatch(text);
        var hasReject = RejectCommandRegex.IsMatch(text);

        var normalizedText = ApproveCommandRegex.Replace(
            text,
            $"/approve {normalizedId}");
        normalizedText = RejectCommandRegex.Replace(
            normalizedText,
            $"/reject {normalizedId}");

        var hasApproveAfterNormalization = ApproveCommandRegex.IsMatch(normalizedText);
        var hasRejectAfterNormalization = RejectCommandRegex.IsMatch(normalizedText);
        if (hasApproveAfterNormalization && hasRejectAfterNormalization)
        {
            return normalizedText;
        }

        var lines = new List<string> { normalizedText };
        if (!hasApproveAfterNormalization || !hasRejectAfterNormalization || (!hasApprove && !hasReject))
        {
            lines.Add(string.Empty);
        }

        if (!hasApproveAfterNormalization)
        {
            lines.Add("Подтвердить:");
            lines.Add($"/approve {normalizedId}");
            lines.Add(string.Empty);
        }

        if (!hasRejectAfterNormalization)
        {
            lines.Add("Отклонить:");
            lines.Add($"/reject {normalizedId}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string NormalizeTelegramText(string text)
    {
        var normalized = string.IsNullOrWhiteSpace(text)
            ? "Агент вернул пустой ответ."
            : text.Trim();

        if (normalized.Length <= MaxTelegramMessageLength)
        {
            return normalized;
        }

        return normalized[..(MaxTelegramMessageLength - 32)] + "\n\n[ответ обрезан]";
    }

    private static int ParseRawEventLimit(string? argument)
    {
        if (string.IsNullOrWhiteSpace(argument))
        {
            return DefaultRawEventLimit;
        }

        return int.TryParse(argument, out var parsedLimit)
            ? Math.Clamp(parsedLimit, 1, MaxRawEventLimit)
            : DefaultRawEventLimit;
    }

    private static string FormatRawEventPayload(string payload)
    {
        var normalizedPayload = payload
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Trim();
        if (normalizedPayload.Length <= MaxRawEventPayloadPreviewLength)
        {
            return normalizedPayload;
        }

        return normalizedPayload[..MaxRawEventPayloadPreviewLength] + "...";
    }

    private static string NormalizeSingleLine(string text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var normalized = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Trim();
        if (normalized.Length <= maxLength)
        {
            return normalized;
        }

        return normalized[..maxLength] + "...";
    }

    private static bool IsReasoningActive(LlmExecutionPlan plan) =>
        plan.EffectiveThinkingMode != LlmEffectiveThinkingMode.Disabled;

    private static bool ShouldUseReasoningSafetyFallback(LlmExecutionPlan plan) =>
        string.Equals(plan.RequestedThinkingMode, LlmThinkingModes.Auto, StringComparison.Ordinal)
        && plan.UsesTools
        && plan.Capabilities.RequiresReasoningContentRoundTripForToolCalls
        && plan.Capabilities.ThinkingControlStyle == LlmThinkingControlStyle.OpenAiCompatibleThinkingObject;

    private static string FormatThinkingMode(LlmEffectiveThinkingMode mode) =>
        mode switch
        {
            LlmEffectiveThinkingMode.Disabled => "disabled",
            LlmEffectiveThinkingMode.Enabled => "enabled",
            _ => "provider-default",
        };

    /// <summary>
    /// Что: ephemeral preview reasoning в Telegram во время длинного ответа.
    /// Зачем: пользователь должен видеть прогресс, если модель думает заметно дольше обычного.
    /// Как: получает streaming reasoning delta, по таймауту создает временное сообщение, периодически редактирует и удаляет после финального ответа.
    /// </summary>
    private sealed class TelegramReasoningPreviewSession
    {
        private readonly ITelegramBotClientAdapter _client;
        private readonly TimeSpan _delay;
        private readonly long _chatId;
        private readonly ILogger _logger;
        private readonly StringBuilder _reasoningBuffer = new();
        private readonly SemaphoreSlim _sync = new(1, 1);
        private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;

        private DateTimeOffset _lastEditedAtUtc = DateTimeOffset.MinValue;
        private int? _messageId;
        private string _lastPreviewText = string.Empty;
        private bool _isCompleted;

        public TelegramReasoningPreviewSession(
            ITelegramBotClientAdapter client,
            long chatId,
            ILogger logger,
            TelegramOptions telegramOptions,
            CancellationToken requestCancellationToken)
        {
            _client = client;
            _chatId = chatId;
            _logger = logger;
            var delaySeconds = Math.Clamp(telegramOptions.ReasoningPreviewDelaySeconds, 1, 30);
            _delay = TimeSpan.FromSeconds(delaySeconds);
            IsEnabled = telegramOptions.ReasoningPreviewEnabled;
            DelaySeconds = delaySeconds;
            if (IsEnabled)
            {
                _ = EnsurePlaceholderAfterDelayAsync(requestCancellationToken);
            }
        }

        public bool IsEnabled { get; }

        public int DelaySeconds { get; }

        public async Task OnReasoningUpdateAsync(
            AgentRuntimeReasoningUpdate update,
            CancellationToken cancellationToken)
        {
            if (!IsEnabled || string.IsNullOrWhiteSpace(update.TextDelta))
            {
                return;
            }

            await _sync.WaitAsync(cancellationToken);
            try
            {
                if (_isCompleted)
                {
                    return;
                }

                _reasoningBuffer.Append(update.TextDelta);

                var now = DateTimeOffset.UtcNow;
                if (now - _startedAtUtc < _delay)
                {
                    return;
                }

                var previewText = BuildPreviewText(_reasoningBuffer.ToString());
                if (string.Equals(previewText, _lastPreviewText, StringComparison.Ordinal))
                {
                    return;
                }

                if (_messageId is null)
                {
                    _messageId = await _client.SendMessageWithIdAsync(
                        _chatId,
                        previewText,
                        cancellationToken);
                    _lastPreviewText = previewText;
                    _lastEditedAtUtc = now;
                    _logger.LogInformation(
                        "Telegram reasoning preview created for chat {TelegramChatId}.",
                        _chatId);
                    return;
                }

                if (now - _lastEditedAtUtc < ReasoningPreviewEditInterval)
                {
                    return;
                }

                await _client.EditMessageTextAsync(
                    _chatId,
                    _messageId.Value,
                    previewText,
                    cancellationToken);
                _lastPreviewText = previewText;
                _lastEditedAtUtc = now;
                _logger.LogDebug(
                    "Telegram reasoning preview updated for chat {TelegramChatId}; text length {PreviewLength}.",
                    _chatId,
                    previewText.Length);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogDebug(
                    exception,
                    "Failed to update Telegram reasoning preview for chat {TelegramChatId}.",
                    _chatId);
            }
            finally
            {
                _sync.Release();
            }
        }

        public async Task CompleteAsync(CancellationToken cancellationToken)
        {
            if (!IsEnabled)
            {
                return;
            }

            await _sync.WaitAsync(cancellationToken);
            try
            {
                if (_isCompleted)
                {
                    return;
                }

                _isCompleted = true;

                if (_messageId is null)
                {
                    return;
                }

                await _client.DeleteMessageAsync(
                    _chatId,
                    _messageId.Value,
                    cancellationToken);
                _logger.LogInformation(
                    "Telegram reasoning preview removed for chat {TelegramChatId}.",
                    _chatId);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogDebug(
                    exception,
                    "Failed to remove Telegram reasoning preview for chat {TelegramChatId}.",
                    _chatId);
            }
            finally
            {
                _sync.Release();
            }
        }

        private async Task EnsurePlaceholderAfterDelayAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(_delay, cancellationToken);
                await _sync.WaitAsync(cancellationToken);
                try
                {
                    if (_isCompleted || _messageId is not null)
                    {
                        return;
                    }

                    var previewText = BuildPreviewText(string.Empty);
                    _messageId = await _client.SendMessageWithIdAsync(
                        _chatId,
                        previewText,
                        cancellationToken);
                    _lastPreviewText = previewText;
                    _lastEditedAtUtc = DateTimeOffset.UtcNow;
                    _logger.LogInformation(
                        "Telegram reasoning preview fallback created for chat {TelegramChatId} after delay {DelaySeconds}s.",
                        _chatId,
                        DelaySeconds);
                }
                finally
                {
                    _sync.Release();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                _logger.LogDebug(
                    exception,
                    "Failed to create Telegram reasoning preview fallback for chat {TelegramChatId}.",
                    _chatId);
            }
        }

        private static string BuildPreviewText(string rawReasoning)
        {
            var normalized = rawReasoning
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Trim();
            if (string.IsNullOrWhiteSpace(normalized))
            {
                return "Думаю над ответом...";
            }

            if (normalized.Length > MaxReasoningPreviewLength)
            {
                normalized = normalized[..MaxReasoningPreviewLength] + "...";
            }

            return string.Join(
                Environment.NewLine,
                "Промежуточные рассуждения:",
                normalized);
        }
    }

    private async Task<T> ExecuteWithTypingIndicatorAsync<T>(
        ITelegramBotClientAdapter client,
        long chatId,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        using var typingCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var typingTask = SendTypingLoopAsync(client, chatId, typingCancellation.Token);
        try
        {
            return await operation(cancellationToken);
        }
        finally
        {
            typingCancellation.Cancel();
            try
            {
                await typingTask;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }
    }

    private async Task SendTypingLoopAsync(
        ITelegramBotClientAdapter client,
        long chatId,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await client.SendTypingAsync(chatId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogDebug(
                    exception,
                    "Failed to send Telegram typing indicator for chat {TelegramChatId}.",
                    chatId);
            }

            try
            {
                await Task.Delay(TypingIndicatorInterval, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private static string FormatPersistedSummary(ConversationSummaryMemory summary) =>
        string.Join(
            Environment.NewLine,
            $"Summary version: {summary.SummaryVersion}",
            $"Updated (UTC): {summary.UpdatedAtUtc:O}",
            $"Source last message id: {summary.SourceLastMessageId}",
            string.Empty,
            summary.Summary);

}
