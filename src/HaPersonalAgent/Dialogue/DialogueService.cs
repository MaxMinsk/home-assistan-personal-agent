using HaPersonalAgent.Agent;
using HaPersonalAgent.Configuration;
using HaPersonalAgent.Identity;
using HaPersonalAgent.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HaPersonalAgent.Dialogue;

/// <summary>
/// Что: transport-agnostic сервис диалога с агентом.
/// Зачем: Telegram и будущий Web UI должны переиспользовать одну логику загрузки истории, вызова IAgentRuntime, сохранения turns и reset.
/// Как: получает DialogueRequest, строит storage key через DialogueConversationKey, загружает bounded history, вызывает runtime и сохраняет только user/assistant turns.
/// </summary>
public sealed class DialogueService
{
    private const int MaxPersistedSummaryLength = 4_000;
    private const int PersistedSummaryRefreshMessageThreshold = 12;

    /// <summary>Сколько версий summary показываем/учитываем при откате (HPA-060).</summary>
    public const int MaxSummaryVersionHistory = 10;
    private const int ApproximateBytesPerToken = 4;
    private const int ApproximateMessageScaffoldingTokens = 6;

    private readonly IAgentRuntime _agentRuntime;
    private readonly IOptions<AgentOptions> _agentOptions;
    private readonly BoundedChatHistoryProvider _boundedChatHistoryProvider;
    private readonly ILogger<DialogueService> _logger;
    private readonly IConversationMemoryStore _memoryStore;
    private readonly ConversationIdentityAdopter? _identityAdopter;

    public DialogueService(
        IAgentRuntime agentRuntime,
        IOptions<AgentOptions> agentOptions,
        BoundedChatHistoryProvider boundedChatHistoryProvider,
        IConversationMemoryStore memoryStore,
        ILogger<DialogueService> logger,
        ConversationIdentityAdopter? identityAdopter = null)
    {
        _agentRuntime = agentRuntime;
        _agentOptions = agentOptions;
        _boundedChatHistoryProvider = boundedChatHistoryProvider;
        _memoryStore = memoryStore;
        _logger = logger;
        _identityAdopter = identityAdopter;
    }

    /// <summary>
    /// HPA-059: перед первым чтением памяти под subject-ключом подтягиваем историю, накопленную до перехода
    /// на новую схему ключей. Проверка ленивая и один раз на ключ за процесс, поэтому на горячем пути её цена
    /// пренебрежима, а память не выглядит «сброшенной» после обновления аддона.
    /// </summary>
    private Task EnsureIdentityAdoptedAsync(string conversationKey, CancellationToken cancellationToken) =>
        _identityAdopter is null
            ? Task.CompletedTask
            : _identityAdopter.EnsureAdoptedAsync(conversationKey, cancellationToken);

    public async Task<AgentRuntimeResponse> SendUserMessageAsync(
        DialogueRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var conversationKey = DialogueConversationKey.Create(request.Conversation);
        await EnsureIdentityAdoptedAsync(conversationKey, cancellationToken);
        var maxMessages = GetMaxContextMessages();
        var persistedSummary = await _memoryStore.GetConversationSummaryAsync(
            conversationKey,
            cancellationToken);
        var latestMessageId = await _memoryStore.GetLatestConversationMessageIdAsync(
            conversationKey,
            cancellationToken);
        var messagesSincePersistedSummary = CountMessagesSinceSummary(
            persistedSummary,
            latestMessageId);
        var memoryRetrievalMode = AgentOptions.NormalizeMemoryRetrievalMode(_agentOptions.Value.MemoryRetrievalMode);
        var autoMemoryRetrievalEnabled = AgentOptions.IsBeforeInvokeRetrieval(memoryRetrievalMode);
        var boundedHistory = await _boundedChatHistoryProvider.LoadAsync(
            conversationKey,
            request.Text,
            maxMessages,
            includeRetrievedMemory: autoMemoryRetrievalEnabled,
            cancellationToken);
        var summaryRefreshDecision = PersistedSummaryRefreshPolicy.EvaluateAuto(
            persistedSummary,
            messagesSincePersistedSummary,
            PersistedSummaryRefreshMessageThreshold,
            request.Text,
            boundedHistory.RecentMessages);
        var combinedMemoryContext = boundedHistory.RetrievedMemoryContext;
        var combinedMemoryCount = boundedHistory.RetrievedMemoryCount;
        var history = boundedHistory.RecentMessages;
        _logger.LogInformation(
            "Dialogue request {CorrelationId} started for {ConversationKey} ({Transport}/{ConversationId}, participant {ParticipantId}) with profile {ExecutionProfile}, text length {TextLength}, history messages {HistoryMessageCount}, memory retrieval mode {MemoryRetrievalMode}, auto retrieval {AutoMemoryRetrievalEnabled}, retrieved memories {RetrievedMemoryCount}, persisted summary present {PersistedSummaryPresent}, persisted summary version {PersistedSummaryVersion}, messages since persisted summary {MessagesSincePersistedSummary}, persisted summary refresh requested {ShouldRefreshPersistedSummary}, persisted summary refresh reason {PersistedSummaryRefreshReason}.",
            request.CorrelationId,
            conversationKey,
            request.Conversation.Transport,
            request.Conversation.ConversationId,
            request.Conversation.ParticipantId,
            request.ExecutionProfile,
            request.Text.Length,
            history.Count,
            memoryRetrievalMode,
            autoMemoryRetrievalEnabled,
            combinedMemoryCount,
            persistedSummary is not null,
            persistedSummary?.SummaryVersion ?? 0,
            messagesSincePersistedSummary,
            summaryRefreshDecision.ShouldRefresh,
            summaryRefreshDecision.Reason);

        var now = DateTimeOffset.UtcNow;
        await _memoryStore.AppendRawEventsAsync(
            new[]
            {
                RawEventEntry.Create(
                    conversationKey,
                    request.Conversation.Transport,
                    request.Conversation.ConversationId,
                    request.Conversation.ParticipantId,
                    DialogueRawEventKinds.UserMessage,
                    request.Text,
                    correlationId: request.CorrelationId,
                    createdAtUtc: now),
            },
            cancellationToken);

        AgentRuntimeResponse response;
        try
        {
            response = await _agentRuntime.SendAsync(
                request.Text,
                AgentContext.Create(
                    correlationId: request.CorrelationId,
                    conversationMessages: history,
                    persistedSummary: persistedSummary?.Summary,
                    retrievedMemoryContext: combinedMemoryContext,
                    retrievedMemoryCount: combinedMemoryCount,
                    shouldRefreshPersistedSummary: summaryRefreshDecision.ShouldRefresh,
                    persistedSummaryRefreshReason: summaryRefreshDecision.Reason,
                    messagesSincePersistedSummary: messagesSincePersistedSummary,
                    memoryRetrievalMode: memoryRetrievalMode,
                    conversationKey: conversationKey,
                    transport: request.Conversation.Transport,
                    conversationId: request.Conversation.ConversationId,
                    participantId: request.Conversation.ParticipantId,
                    executionProfile: request.ExecutionProfile),
                request.OnReasoningUpdate,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            const string fallbackText = "Не смог обработать сообщение из-за внутренней ошибки агента. Запрос не сохранен в историю диалога.";
            await _memoryStore.AppendRawEventsAsync(
                new[]
                {
                    RawEventEntry.Create(
                        conversationKey,
                        request.Conversation.Transport,
                        request.Conversation.ConversationId,
                        request.Conversation.ParticipantId,
                        DialogueRawEventKinds.AssistantMessage,
                        fallbackText,
                        sourceId: "runtime-error",
                        correlationId: request.CorrelationId),
                },
                cancellationToken);
            _logger.LogWarning(
                exception,
                "Agent runtime failed for dialogue request {CorrelationId}.",
                request.CorrelationId);

            return new AgentRuntimeResponse(
                request.CorrelationId,
                IsConfigured: false,
                fallbackText,
                _agentRuntime.GetHealth());
        }

        if (!response.IsConfigured)
        {
            await _memoryStore.AppendRawEventsAsync(
                new[]
                {
                    RawEventEntry.Create(
                        conversationKey,
                        request.Conversation.Transport,
                        request.Conversation.ConversationId,
                        request.Conversation.ParticipantId,
                        DialogueRawEventKinds.AssistantMessage,
                        NormalizeRawEventPayload(response.Text),
                        sourceId: "runtime-not-configured",
                        correlationId: request.CorrelationId),
                },
                cancellationToken);
            _logger.LogInformation(
                "Dialogue request {CorrelationId} completed without persisted turn because runtime is not configured or provider call failed.",
                request.CorrelationId);
            return response;
        }

        var assistantTextForPersistence = GetAssistantTextForPersistence(response.Text);
        await _memoryStore.AppendConversationMessagesAsync(
            conversationKey,
            new[]
            {
                new AgentConversationMessage(AgentConversationRole.User, request.Text, now),
                new AgentConversationMessage(AgentConversationRole.Assistant, assistantTextForPersistence, DateTimeOffset.UtcNow),
            },
            cancellationToken);
        await _memoryStore.AppendRawEventsAsync(
            new[]
            {
                RawEventEntry.Create(
                    conversationKey,
                    request.Conversation.Transport,
                    request.Conversation.ConversationId,
                    request.Conversation.ParticipantId,
                    DialogueRawEventKinds.AssistantMessage,
                    NormalizeRawEventPayload(assistantTextForPersistence),
                    correlationId: request.CorrelationId),
            },
            cancellationToken);

        await _boundedChatHistoryProvider.TrimOverflowAsync(
            conversationKey,
            maxMessages,
            cancellationToken);
        await PersistSummaryCandidateIfNeededAsync(
            conversationKey,
            response.PersistedSummaryCandidate,
            persistedSummary,
            cancellationToken,
            summaryRefreshDecision.Reason);
        _logger.LogInformation(
            "Dialogue request {CorrelationId} completed and persisted user/assistant turns for {ConversationKey}; response length {ResponseLength}.",
            request.CorrelationId,
            conversationKey,
            response.Text.Length);

        return response;
    }

    public async Task ResetAsync(
        DialogueConversation conversation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        var conversationKey = DialogueConversationKey.Create(conversation);
        await _memoryStore.ClearConversationMessagesAsync(
            conversationKey,
            cancellationToken);
        await _memoryStore.ClearConversationSummaryAsync(
            conversationKey,
            cancellationToken);
        await _memoryStore.AppendRawEventsAsync(
            new[]
            {
                RawEventEntry.Create(
                    conversationKey,
                    conversation.Transport,
                    conversation.ConversationId,
                    conversation.ParticipantId,
                    DialogueRawEventKinds.ContextReset,
                    "User requested context reset."),
            },
            cancellationToken);
        _logger.LogInformation(
            "Dialogue context reset for {ConversationKey}.",
            conversationKey);
    }

    public async Task<ConversationSummaryMemory?> GetPersistedSummaryAsync(
        DialogueConversation conversation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        var conversationKey = DialogueConversationKey.Create(conversation);
        return await _memoryStore.GetConversationSummaryAsync(
            conversationKey,
            cancellationToken);
    }

    /// <summary>
    /// Что: история версий persisted summary, свежие первыми.
    /// Зачем: HPA-060 — увидеть, что изменилось в долгой памяти, и понять, какая версия была до неудачной свёртки.
    /// </summary>
    public async Task<IReadOnlyList<ConversationSummaryVersion>> GetSummaryVersionsAsync(
        DialogueConversation conversation,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        var conversationKey = DialogueConversationKey.Create(conversation);
        await EnsureIdentityAdoptedAsync(conversationKey, cancellationToken);
        return await _memoryStore.GetConversationSummaryVersionsAsync(conversationKey, limit, cancellationToken);
    }

    /// <summary>
    /// Что: откат persisted summary на одну из сохранённых версий.
    /// Зачем: HPA-060 — рекурсивное слияние (new = merge(old, tail)) переносит ошибку одной свёртки во все
    /// следующие, и без отката испорченная долгая память не лечится ничем, кроме полного сброса контекста.
    /// Как: откат идёт ВПЕРЁД — текст выбранной версии записывается как НОВАЯ версия. История остаётся
    /// append-only, поэтому откат самого отката тоже возможен. source_last_message_id берём текущий, иначе
    /// счётчик «сообщений с последней summary» скакнул бы назад и спровоцировал лишнюю пересборку.
    /// </summary>
    public async Task<PersistedSummaryRefreshResult> RollbackPersistedSummaryAsync(
        DialogueConversation conversation,
        int targetVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        var conversationKey = DialogueConversationKey.Create(conversation);
        await EnsureIdentityAdoptedAsync(conversationKey, cancellationToken);

        var versions = await _memoryStore.GetConversationSummaryVersionsAsync(
            conversationKey,
            limit: MaxSummaryVersionHistory,
            cancellationToken);
        if (versions.Count == 0)
        {
            return new PersistedSummaryRefreshResult(
                IsConfigured: true,
                IsUpdated: false,
                "История версий summary пуста — откатывать нечего.");
        }

        var current = await _memoryStore.GetConversationSummaryAsync(conversationKey, cancellationToken);

        // targetVersion <= 0 означает «на предыдущую»: самая частая операция после плохой свёртки.
        var target = targetVersion > 0
            ? versions.FirstOrDefault(version => version.SummaryVersion == targetVersion)
            : versions.FirstOrDefault(version => version.SummaryVersion != (current?.SummaryVersion ?? 0));
        if (target is null)
        {
            var available = string.Join(", ", versions.Select(version => version.SummaryVersion));
            return new PersistedSummaryRefreshResult(
                IsConfigured: true,
                IsUpdated: false,
                $"Версия {targetVersion} не найдена. Доступные версии: {available}.",
                current);
        }

        var latestMessageId = await _memoryStore.GetLatestConversationMessageIdAsync(conversationKey, cancellationToken);
        var restored = new ConversationSummaryMemory(
            conversationKey,
            target.Summary,
            DateTimeOffset.UtcNow,
            latestMessageId ?? target.SourceLastMessageId,
            (current?.SummaryVersion ?? target.SummaryVersion) + 1);

        await _memoryStore.UpsertConversationSummaryAsync(
            restored,
            cancellationToken,
            PersistedSummaryRefreshReasons.Rollback);

        _logger.LogInformation(
            "Persisted summary rolled back for {ConversationKey}: restored text of version {TargetVersion} as new version {NewVersion}.",
            conversationKey,
            target.SummaryVersion,
            restored.SummaryVersion);

        return new PersistedSummaryRefreshResult(
            IsConfigured: true,
            IsUpdated: true,
            $"Summary откачен на версию {target.SummaryVersion} и сохранён как версия {restored.SummaryVersion}.",
            restored);
    }

    public async Task<IReadOnlyList<RawEventRecord>> GetRawEventsAsync(
        DialogueConversation conversation,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        var conversationKey = DialogueConversationKey.Create(conversation);
        return await _memoryStore.GetRawEventsAsync(
            conversationKey,
            limit,
            cancellationToken);
    }

    public async Task<PersistedSummaryRefreshResult> RefreshPersistedSummaryAsync(
        DialogueConversation conversation,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        var conversationKey = DialogueConversationKey.Create(conversation);
        var maxMessages = GetMaxContextMessages();
        var persistedSummary = await _memoryStore.GetConversationSummaryAsync(
            conversationKey,
            cancellationToken);
        var latestMessageId = await _memoryStore.GetLatestConversationMessageIdAsync(
            conversationKey,
            cancellationToken);
        var messagesSincePersistedSummary = CountMessagesSinceSummary(
            persistedSummary,
            latestMessageId);
        var history = await _memoryStore.GetConversationMessagesAsync(
            conversationKey,
            maxMessages,
            cancellationToken);
        if (history.Count == 0)
        {
            return new PersistedSummaryRefreshResult(
                IsConfigured: true,
                IsUpdated: false,
                "В этом чате пока нет истории для пересборки summary.",
                persistedSummary);
        }

        _logger.LogInformation(
            "Persisted summary refresh {CorrelationId} started for {ConversationKey}; history messages {HistoryMessageCount}, persisted summary present {PersistedSummaryPresent}, persisted summary version {PersistedSummaryVersion}, messages since persisted summary {MessagesSincePersistedSummary}, refresh reason {PersistedSummaryRefreshReason}.",
            correlationId,
            conversationKey,
            history.Count,
            persistedSummary is not null,
            persistedSummary?.SummaryVersion ?? 0,
            messagesSincePersistedSummary,
            PersistedSummaryRefreshReasons.Manual);

        AgentRuntimeResponse response;
        try
        {
            response = await _agentRuntime.SendAsync(
                "Service request: refresh persisted conversation summary memory for this dialogue context.",
                AgentContext.Create(
                    correlationId: correlationId,
                    conversationMessages: history,
                    persistedSummary: persistedSummary?.Summary,
                    shouldRefreshPersistedSummary: true,
                    persistedSummaryRefreshReason: PersistedSummaryRefreshReasons.Manual,
                    forcePersistedSummaryRefresh: true,
                    messagesSincePersistedSummary: Math.Max(
                        messagesSincePersistedSummary,
                        PersistedSummaryRefreshMessageThreshold),
                    conversationKey: conversationKey,
                    transport: conversation.Transport,
                    conversationId: conversation.ConversationId,
                    participantId: conversation.ParticipantId,
                    executionProfile: LlmExecutionProfile.Summarization),
                onReasoningUpdate: null,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Persisted summary refresh {CorrelationId} failed for {ConversationKey}.",
                correlationId,
                conversationKey);
            return new PersistedSummaryRefreshResult(
                IsConfigured: false,
                IsUpdated: false,
                "Не удалось пересобрать persisted summary из-за внутренней ошибки агента.",
                persistedSummary);
        }

        if (!response.IsConfigured)
        {
            _logger.LogInformation(
                "Persisted summary refresh {CorrelationId} finished without update because runtime is not configured.",
                correlationId);
            return new PersistedSummaryRefreshResult(
                IsConfigured: false,
                IsUpdated: false,
                response.Text,
                persistedSummary);
        }

        if (string.IsNullOrWhiteSpace(response.PersistedSummaryCandidate))
        {
            _logger.LogInformation(
                "Persisted summary refresh {CorrelationId} returned no summary candidate for {ConversationKey}.",
                correlationId,
                conversationKey);
            return new PersistedSummaryRefreshResult(
                IsConfigured: true,
                IsUpdated: false,
                "Не удалось получить новый persisted summary. Попробуй позже.",
                persistedSummary);
        }

        await PersistSummaryCandidateIfNeededAsync(
            conversationKey,
            response.PersistedSummaryCandidate,
            persistedSummary,
            cancellationToken,
            PersistedSummaryRefreshReasons.Manual);
        var refreshedSummary = await _memoryStore.GetConversationSummaryAsync(
            conversationKey,
            cancellationToken);
        if (refreshedSummary is null)
        {
            return new PersistedSummaryRefreshResult(
                IsConfigured: true,
                IsUpdated: false,
                "Persisted summary не появился после refresh. Попробуй позже.");
        }

        var isUpdated = refreshedSummary.SummaryVersion > (persistedSummary?.SummaryVersion ?? 0);
        _logger.LogInformation(
            "Persisted summary refresh {CorrelationId} completed for {ConversationKey}; updated {IsUpdated}, version {SummaryVersion}, source last message id {SourceLastMessageId}.",
            correlationId,
            conversationKey,
            isUpdated,
            refreshedSummary.SummaryVersion,
            refreshedSummary.SourceLastMessageId);

        return new PersistedSummaryRefreshResult(
            IsConfigured: true,
            IsUpdated: isUpdated,
            Message: isUpdated
                ? "Persisted summary пересобран."
                : "Persisted summary уже актуален, изменений нет.",
            refreshedSummary);
    }

    /// <summary>
    /// Что: недавняя история диалога для восстановления в UI при загрузке.
    /// Зачем: веб-чат стартует пустым, из-за чего после рестарта/апдейта казалось, что агент «забыл» — хотя история персистентна в SQLite.
    /// Как: отдаёт то же окно сообщений, что используется для контекста рантайма, из store; порядок хронологический.
    /// </summary>
    public async Task<IReadOnlyList<AgentConversationMessage>> GetRecentMessagesAsync(
        DialogueConversation conversation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        var conversationKey = DialogueConversationKey.Create(conversation);
        await EnsureIdentityAdoptedAsync(conversationKey, cancellationToken);
        var maxMessages = GetMaxContextMessages();
        return await _memoryStore.GetConversationMessagesAsync(conversationKey, maxMessages, cancellationToken);
    }

    public async Task<DialogueContextSnapshot> GetContextSnapshotAsync(
        DialogueConversation conversation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        var conversationKey = DialogueConversationKey.Create(conversation);
        await EnsureIdentityAdoptedAsync(conversationKey, cancellationToken);
        var maxMessages = GetMaxContextMessages();
        var storedMessageCount = await _memoryStore.GetConversationMessageCountAsync(
            conversationKey,
            cancellationToken);
        var archivedMessageCount = await _memoryStore.GetArchivedConversationMessageCountAsync(
            conversationKey,
            cancellationToken);
        var loadedHistoryMessages = await _memoryStore.GetConversationMessagesAsync(
            conversationKey,
            maxMessages,
            cancellationToken);
        var rawEventCount = await _memoryStore.GetRawEventCountAsync(
            conversationKey,
            cancellationToken);
        var memoryRetrievalMode = AgentOptions.NormalizeMemoryRetrievalMode(_agentOptions.Value.MemoryRetrievalMode);
        var autoMemoryRetrievalEnabled = AgentOptions.IsBeforeInvokeRetrieval(memoryRetrievalMode);
        var summary = await _memoryStore.GetConversationSummaryAsync(
            conversationKey,
            cancellationToken);
        var contextTokenEstimate = EstimateContextTokenUsage(
            loadedHistoryMessages,
            summary?.Summary);
        var latestMessageId = await _memoryStore.GetLatestConversationMessageIdAsync(
            conversationKey,
            cancellationToken);
        var messagesSinceSummary = CountMessagesSinceSummary(summary, latestMessageId);
        var summaryQuality = PersistedSummaryQualityAnalyzer.Analyze(summary?.Summary);
        var summaryRefreshDecision = PersistedSummaryRefreshPolicy.EvaluateStatus(
            summary,
            messagesSinceSummary,
            PersistedSummaryRefreshMessageThreshold);
        var historyToSummaryCompressionRatio = contextTokenEstimate.SummaryTokens <= 0
            ? 0d
            : Math.Round(
                contextTokenEstimate.HistoryTokens / (double)contextTokenEstimate.SummaryTokens,
                2);

        return new DialogueContextSnapshot(
            conversationKey,
            StoredMessageCount: storedMessageCount,
            ArchivedMessageCount: archivedMessageCount,
            RawEventCount: rawEventCount,
            MemoryRetrievalMode: memoryRetrievalMode,
            MemoryRetrievalBeforeInvokeEnabled: autoMemoryRetrievalEnabled,
            MemoryRetrievalOnDemandToolEnabled: !autoMemoryRetrievalEnabled,
            MaxContextMessages: maxMessages,
            LoadedHistoryMessageCount: loadedHistoryMessages.Count,
            MessagesSincePersistedSummary: messagesSinceSummary,
            PersistedSummaryRefreshThreshold: PersistedSummaryRefreshMessageThreshold,
            PersistedSummaryRefreshSuggested: summaryRefreshDecision.ShouldRefresh,
            PersistedSummaryRefreshReason: summaryRefreshDecision.Reason,
            PersistedSummaryPresent: summary is not null,
            PersistedSummaryLength: summary?.Summary.Length ?? 0,
            PersistedSummaryVersion: summary?.SummaryVersion ?? 0,
            PersistedSummarySourceLastMessageId: summary?.SourceLastMessageId ?? 0,
            PersistedSummaryStructuredContract: summaryQuality.HasStructuredContract,
            PersistedSummaryFactsCount: summaryQuality.FactsCount,
            PersistedSummaryConflictsCount: summaryQuality.ConflictsCount,
            PersistedSummaryHistoryToSummaryCompressionRatio: historyToSummaryCompressionRatio,
            EstimatedContextTokenCount: contextTokenEstimate.TotalTokens,
            EstimatedHistoryTokenCount: contextTokenEstimate.HistoryTokens,
            EstimatedPersistedSummaryTokenCount: contextTokenEstimate.SummaryTokens,
            EstimatedMessageScaffoldingTokenCount: contextTokenEstimate.ScaffoldingTokens);
    }

    public async Task<AgentContext> BuildRoutingProbeContextAsync(
        DialogueConversation conversation,
        string userMessage,
        LlmExecutionProfile executionProfile,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        ArgumentException.ThrowIfNullOrWhiteSpace(userMessage);

        var conversationKey = DialogueConversationKey.Create(conversation);
        var maxMessages = GetMaxContextMessages();
        var persistedSummary = await _memoryStore.GetConversationSummaryAsync(
            conversationKey,
            cancellationToken);
        var latestMessageId = await _memoryStore.GetLatestConversationMessageIdAsync(
            conversationKey,
            cancellationToken);
        var messagesSincePersistedSummary = CountMessagesSinceSummary(
            persistedSummary,
            latestMessageId);
        var memoryRetrievalMode = AgentOptions.NormalizeMemoryRetrievalMode(_agentOptions.Value.MemoryRetrievalMode);
        var autoMemoryRetrievalEnabled = AgentOptions.IsBeforeInvokeRetrieval(memoryRetrievalMode);
        var boundedHistory = await _boundedChatHistoryProvider.LoadAsync(
            conversationKey,
            userMessage,
            maxMessages,
            includeRetrievedMemory: autoMemoryRetrievalEnabled,
            cancellationToken);
        var summaryRefreshDecision = PersistedSummaryRefreshPolicy.EvaluateAuto(
            persistedSummary,
            messagesSincePersistedSummary,
            PersistedSummaryRefreshMessageThreshold,
            userMessage,
            boundedHistory.RecentMessages);
        var combinedMemoryContext = boundedHistory.RetrievedMemoryContext;
        var combinedMemoryCount = boundedHistory.RetrievedMemoryCount;

        return AgentContext.Create(
            correlationId: $"router-probe-{Guid.NewGuid():N}",
            conversationMessages: boundedHistory.RecentMessages,
            persistedSummary: persistedSummary?.Summary,
            retrievedMemoryContext: combinedMemoryContext,
            retrievedMemoryCount: combinedMemoryCount,
            shouldRefreshPersistedSummary: summaryRefreshDecision.ShouldRefresh,
            persistedSummaryRefreshReason: summaryRefreshDecision.Reason,
            messagesSincePersistedSummary: messagesSincePersistedSummary,
            memoryRetrievalMode: memoryRetrievalMode,
            conversationKey: conversationKey,
            transport: conversation.Transport,
            conversationId: conversation.ConversationId,
            participantId: conversation.ParticipantId,
            executionProfile: executionProfile);
    }

    public Task RecordSystemNotificationAsync(
        DialogueSystemNotification notification,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var conversation = notification.Conversation;
        var conversationKey = DialogueConversationKey.Create(conversation);

        _logger.LogInformation(
            "System notification {NotificationKind} for {ConversationKey} will be appended to raw event store and excluded from dialogue memory.",
            notification.Kind,
            conversationKey);

        return _memoryStore.AppendRawEventsAsync(
            new[]
            {
                RawEventEntry.Create(
                    conversationKey,
                    conversation.Transport,
                    conversation.ConversationId,
                    conversation.ParticipantId,
                    DialogueRawEventKinds.SystemNotification,
                    notification.Text,
                    sourceId: notification.SourceId,
                    createdAtUtc: notification.CreatedAtUtc),
            },
            cancellationToken);
    }

    private int GetMaxContextMessages()
    {
        var maxTurns = Math.Clamp(_agentOptions.Value.ConversationContextMaxTurns, 0, 50);
        return maxTurns * 2;
    }

    private async Task PersistSummaryCandidateIfNeededAsync(
        string conversationKey,
        string? summaryCandidate,
        ConversationSummaryMemory? currentSummary,
        CancellationToken cancellationToken,
        string? refreshReason = null)
    {
        if (string.IsNullOrWhiteSpace(summaryCandidate))
        {
            return;
        }

        var normalizedSummary = NormalizeSummaryCandidate(summaryCandidate);
        if (normalizedSummary.Length == 0)
        {
            return;
        }

        var latestMessageId = await _memoryStore.GetLatestConversationMessageIdAsync(
            conversationKey,
            cancellationToken);
        if (!latestMessageId.HasValue)
        {
            return;
        }

        if (currentSummary is not null
            && string.Equals(currentSummary.Summary, normalizedSummary, StringComparison.Ordinal))
        {
            if (latestMessageId.Value > currentSummary.SourceLastMessageId)
            {
                await _memoryStore.UpsertConversationSummaryAsync(
                    currentSummary with
                    {
                        UpdatedAtUtc = DateTimeOffset.UtcNow,
                        SourceLastMessageId = latestMessageId.Value,
                    },
                    cancellationToken);
            }

            _logger.LogInformation(
                "Persisted summary text is unchanged for {ConversationKey}; source last message id advanced from {PreviousSourceLastMessageId} to {SourceLastMessageId} without incrementing version.",
                conversationKey,
                currentSummary.SourceLastMessageId,
                Math.Max(currentSummary.SourceLastMessageId, latestMessageId.Value));
            return;
        }

        var nextVersion = (currentSummary?.SummaryVersion ?? 0) + 1;
        await _memoryStore.UpsertConversationSummaryAsync(
            new ConversationSummaryMemory(
                conversationKey,
                normalizedSummary,
                DateTimeOffset.UtcNow,
                latestMessageId.Value,
                nextVersion),
            cancellationToken,
            refreshReason);
        _logger.LogInformation(
            "Persisted conversation summary updated for {ConversationKey}; version {SummaryVersion}, source last message id {SourceLastMessageId}, length {SummaryLength}.",
            conversationKey,
            nextVersion,
            latestMessageId.Value,
            normalizedSummary.Length);
    }

    private static string NormalizeSummaryCandidate(string summaryCandidate)
    {
        var normalized = summaryCandidate
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Trim();
        while (normalized.Contains("\n\n\n", StringComparison.Ordinal))
        {
            normalized = normalized.Replace("\n\n\n", "\n\n", StringComparison.Ordinal);
        }

        return LimitSummaryLength(normalized);
    }

    private static string NormalizeRawEventPayload(string payload) =>
        string.IsNullOrWhiteSpace(payload)
            ? "[empty]"
            : payload;

    private static string LimitSummaryLength(string summary) =>
        summary.Length <= MaxPersistedSummaryLength
            ? summary
            : summary[..MaxPersistedSummaryLength];

    private static string GetAssistantTextForPersistence(string responseText)
    {
        if (!responseText.StartsWith("[context-summary]", StringComparison.Ordinal))
        {
            return responseText;
        }

        const string windowsSeparator = "\r\n\r\n";
        const string unixSeparator = "\n\n";

        var separatorIndex = responseText.IndexOf(windowsSeparator, StringComparison.Ordinal);
        var separatorLength = windowsSeparator.Length;
        if (separatorIndex < 0)
        {
            separatorIndex = responseText.IndexOf(unixSeparator, StringComparison.Ordinal);
            separatorLength = unixSeparator.Length;
        }

        if (separatorIndex < 0)
        {
            return responseText;
        }

        var content = responseText[(separatorIndex + separatorLength)..].TrimStart('\r', '\n');
        return string.IsNullOrWhiteSpace(content)
            ? responseText
            : content;
    }

    private static int CountMessagesSinceSummary(
        ConversationSummaryMemory? summary,
        long? latestMessageId)
    {
        if (summary is null || !latestMessageId.HasValue)
        {
            return 0;
        }

        var delta = latestMessageId.Value - summary.SourceLastMessageId;
        if (delta <= 0)
        {
            return 0;
        }

        return delta >= int.MaxValue
            ? int.MaxValue
            : (int)delta;
    }

    private static ContextTokenEstimate EstimateContextTokenUsage(
        IReadOnlyList<AgentConversationMessage> loadedHistoryMessages,
        string? persistedSummary)
    {
        var historyTokens = 0;
        var scaffoldingBlocks = 0;
        foreach (var message in loadedHistoryMessages)
        {
            if (string.IsNullOrWhiteSpace(message.Text))
            {
                continue;
            }

            historyTokens += EstimateTextTokens(message.Text);
            scaffoldingBlocks++;
        }

        var summaryTokens = 0;
        if (!string.IsNullOrWhiteSpace(persistedSummary))
        {
            summaryTokens = EstimateTextTokens(persistedSummary);
            scaffoldingBlocks++;
        }

        var scaffoldingTokens = scaffoldingBlocks * ApproximateMessageScaffoldingTokens;
        return new ContextTokenEstimate(
            historyTokens + summaryTokens + scaffoldingTokens,
            historyTokens,
            summaryTokens,
            scaffoldingTokens);
    }

    private static int EstimateTextTokens(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var byteCount = System.Text.Encoding.UTF8.GetByteCount(text);
        return Math.Max(1, (int)Math.Ceiling(byteCount / (double)ApproximateBytesPerToken));
    }

    private readonly record struct ContextTokenEstimate(
        int TotalTokens,
        int HistoryTokens,
        int SummaryTokens,
        int ScaffoldingTokens);
}
