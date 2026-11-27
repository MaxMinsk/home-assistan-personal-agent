using HaPersonalAgent.Configuration;
using HaPersonalAgent.Confirmation;
using HaPersonalAgent.HomeAssistant;
using HaPersonalAgent.Memory;
using HaPersonalAgent.Search;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text;
using System.Text.Json;

namespace HaPersonalAgent.Agent;

/// <summary>
/// Что: каталог agent tools и runtime instructions для конкретного run.
/// Зачем: сборка tools/instructions имеет отдельную ответственность и не должна раздувать orchestration-класс.
/// Как: по execution profile, context и доступным инфраструктурным зависимостям возвращает список AITool и текст инструкций.
/// </summary>
public sealed class AgentToolCatalog
{
    private const int ConversationMemorySearchDefaultTopK = 4;
    private const int ConversationMemorySearchMaxTopK = 25;
    private static readonly JsonSerializerOptions ToolJsonOptions = new(JsonSerializerDefaults.Web);

    private const string BaseInstructions =
        """
        You are Home Assistant Personal Agent, a learning-first assistant built to explore Microsoft Agent Framework.
        Keep answers concise and practical.
        Use the status tool when the user asks about application status, version, uptime, configuration mode, or health.
        Use the home_assistant_mcp_status tool when the user asks whether MCP is available, why Home Assistant access fails, or which Home Assistant MCP tools are visible.
        Use Home Assistant MCP tools only for read-only questions about current home state, history, or diagnostics.
        For Home Assistant requests that change state, call propose_home_assistant_mcp_action when it is available.
        When the memory tools are available, use memory_recall to look up durable long-term facts about the user before answering, and call propose_memory_save to persist an important durable fact (it requires explicit user approval, like other write actions).
        Never claim a Home Assistant control action was executed until the app reports completion after user approval.
        Never reveal secrets or raw tokens.
        """;

    private readonly AgentStatusTool _statusTool;
    private readonly HomeAssistantMcpStatusTool? _homeAssistantMcpStatusTool;
    private readonly IConfirmationService? _confirmationService;
    private readonly IMemoryMcpClient? _memoryMcpClient;
    private readonly IOptions<MemoryMcpOptions>? _memoryMcpOptions;
    private readonly IWebSearchProvider? _webSearchProvider;
    private readonly IScheduledAgentBridge? _scheduledAgentBridge;
    private readonly ILogger<AgentToolCatalog> _logger;

    public AgentToolCatalog(
        AgentStatusTool statusTool,
        ILogger<AgentToolCatalog> logger,
        HomeAssistantMcpStatusTool? homeAssistantMcpStatusTool = null,
        IConfirmationService? confirmationService = null,
        IMemoryMcpClient? memoryMcpClient = null,
        IOptions<MemoryMcpOptions>? memoryMcpOptions = null,
        IWebSearchProvider? webSearchProvider = null,
        IScheduledAgentBridge? scheduledAgentBridge = null)
    {
        _webSearchProvider = webSearchProvider;
        _scheduledAgentBridge = scheduledAgentBridge;
        _statusTool = statusTool ?? throw new ArgumentNullException(nameof(statusTool));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _homeAssistantMcpStatusTool = homeAssistantMcpStatusTool;
        _confirmationService = confirmationService;
        _memoryMcpClient = memoryMcpClient;
        _memoryMcpOptions = memoryMcpOptions;
    }

    public IReadOnlyList<AITool> CreateTools(
        AgentContext context,
        LlmExecutionPlan executionPlan,
        HomeAssistantMcpAgentToolSet homeAssistantMcpTools)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(executionPlan);
        ArgumentNullException.ThrowIfNull(homeAssistantMcpTools);

        var tools = new List<AITool>();
        if (!executionPlan.UsesTools)
        {
            return tools;
        }

        var statusTool = AIFunctionFactory.Create(
            (Func<AgentStatusSnapshot>)_statusTool.GetStatus,
            name: "status",
            description: "Returns non-secret application version, uptime, configuration mode, and health details.",
            serializerOptions: null);
        tools.Add(statusTool);

        if (_homeAssistantMcpStatusTool is not null)
        {
            tools.Add(AIFunctionFactory.Create(
                (Func<CancellationToken, Task<HomeAssistantMcpDiscoveryResult>>)_homeAssistantMcpStatusTool.GetStatusAsync,
                name: "home_assistant_mcp_status",
                description: "Returns Home Assistant MCP reachability, auth state, endpoint, and discovered tools/prompts without revealing tokens.",
                serializerOptions: null));
        }

        // Политика run'а решает, какие инструменты доступны: фоновый research-запуск идёт без пользователя
        // (нет управления устройствами и предложений записи), а владелец агента дополнительно ограничивает оси галочками.
        var toolPolicy = context.EffectiveToolPolicy;

        if (toolPolicy.AllowHomeAssistantRead)
        {
            tools.AddRange(homeAssistantMcpTools.Tools);
        }

        if (_webSearchProvider is { IsConfigured: true } && toolPolicy.AllowWebSearch)
        {
            tools.Add(CreateWebSearchTool());
        }

        if (_confirmationService is not null
            && homeAssistantMcpTools.ConfirmationRequiredTools.Count > 0
            && toolPolicy.AllowControlActions)
        {
            tools.Add(CreateHomeAssistantActionProposalTool(
                context,
                homeAssistantMcpTools.ConfirmationRequiredTools));
        }

        if (_memoryMcpClient is not null)
        {
            tools.Add(CreateMemoryMcpStatusTool());
        }

        if (_memoryMcpClient is not null && _memoryMcpOptions?.Value.IsConfigured == true && toolPolicy.AllowMemoryRead)
        {
            tools.Add(CreateMemoryRecallTool(context));
            tools.Add(CreateMemoryTagsTool());
            if (_confirmationService is not null && toolPolicy.AllowMemoryWrite)
            {
                tools.Add(CreateMemorySaveProposalTool(context));
            }
        }

        // HPA-043/044: мост к плановым агентам — только для интерактивного агента (не для фоновых запусков).
        if (_scheduledAgentBridge is not null && toolPolicy.AllowScheduledAgentRouting)
        {
            tools.Add(CreateListScheduledAgentsTool());
            tools.Add(CreateNoteForScheduledAgentTool());
            tools.Add(CreateScheduledAgentBriefingTool());
        }

        return tools;
    }

    public string CreateInstructions(
        AgentContext context,
        LlmExecutionPlan executionPlan,
        HomeAssistantMcpAgentToolSet homeAssistantMcpTools)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(executionPlan);
        ArgumentNullException.ThrowIfNull(homeAssistantMcpTools);

        var instructions = new StringBuilder(BaseInstructions);

        instructions.AppendLine();
        instructions.AppendLine($"Current date/time (UTC): {DateTimeOffset.UtcNow:O}. Use this for any age, relative-date (\"tomorrow\"/\"in a week\"), scheduling, or memory-timestamp reasoning; do not rely on a date remembered from earlier in the conversation.");

        if (!executionPlan.UsesTools)
        {
            instructions.AppendLine();
            instructions.AppendLine(
                "This run uses a no-tools profile. Do not claim to inspect Home Assistant, call tools, read files, or control devices.");
            instructions.AppendLine(
                "This is the cost-optimized profile (" + context.ExecutionProfile + "); tools are intentionally withheld here, this is NOT an error or outage.");
            instructions.AppendLine(
                "If the user asks for live home state or control, explain that this requires the normal tool-enabled dialogue profile.");
            return instructions.ToString();
        }

        instructions.AppendLine();
        instructions.AppendLine("Active execution profile: " + context.ExecutionProfile + ".");

        if (_confirmationService is not null
            && homeAssistantMcpTools.ConfirmationRequiredTools.Count > 0
            && context.EffectiveToolPolicy.AllowControlActions)
        {
            instructions.AppendLine();
            instructions.AppendLine(
                "Home Assistant control workflow: prepare actions only through propose_home_assistant_mcp_action with exact toolName, JSON object argumentsJson, short summary, and explicit risk.");
            instructions.AppendLine(
                "After proposal, tell the user to approve or reject with the commands returned by the tool.");
            instructions.AppendLine("Confirmation-required MCP tools: " + FormatToolList(homeAssistantMcpTools.ConfirmationRequiredTools, maxTools: 30));
        }
        else
        {
            instructions.AppendLine();
            instructions.AppendLine("Home Assistant control workflow is unavailable in this run; explain that control requires confirmation.");
        }

        instructions.AppendLine();
        instructions.AppendLine("Conversation memory retrieval mode: " + context.MemoryRetrievalMode + ".");
        if (string.Equals(context.MemoryRetrievalMode, AgentOptions.MemoryRetrievalModeOnDemandTool, StringComparison.Ordinal))
        {
            instructions.AppendLine("Long-term memory is not auto-injected in this mode; call memory_recall when you need durable facts from long-term memory.");
        }
        else
        {
            instructions.AppendLine("Relevant durable long-term memory is auto-injected as context before this run when long-term memory is available.");
        }

        if (_memoryMcpClient is not null && _memoryMcpOptions?.Value.IsConfigured == true)
        {
            instructions.AppendLine("Long-term memory tools are available: memory_recall (searches ALL the user's memory across every domain by default — home, development/software-projects, kitchen, etc.; pass domain and/or project to narrow, e.g. project 'memory-mcp'), memory_tags (discover facet tags, scope-aware — only lists tags you can actually retrieve), propose_memory_save (save a durable fact via approval), memory_mcp_status (check Memory MCP availability).");
            instructions.AppendLine("Grounding rule (no fabrication) — this is strict: before you answer ANYTHING about the user's projects, backlog, saved notes or facts, you MUST call memory_recall first (it is cross-domain; add project=<name> when the user names a project). Answer only from what a tool actually returned. If memory_recall returns no hits, say plainly that you found nothing and ask the user — NEVER invent a project, a backlog, task lists, facts, names or counts to fill the gap, and never present a plausible-sounding summary as if it came from memory. Never claim you saved or updated a note unless a save/upsert tool reported success; proposing a save still needs explicit user approval.");
            instructions.AppendLine("A tag or facet COUNT is not a finding: memory_tags telling you 'feature:x (74)' only means that facet exists — it is NOT evidence of a project or 'active work area'. Never report a topic, project or work area (and never persist one to memory) unless memory_recall actually returned at least one underlying note for it. If a tag looks interesting, recall it; if the recall is empty, treat the tag as unconfirmed and say so.");
            instructions.AppendLine("Memory is structured: notes have a type (e.g. seed_variety, fact, equipment, recipe) and facet tags (e.g. crop:pepper, form:seeds, heat:none, use:container, have/want). The full-text index matches exact word forms with AND, so a raw question often misses — for 'how many / which / list X' questions prefer a STRUCTURED search: call memory_recall with tags (e.g. 'crop:pepper') and/or type (e.g. 'seed_variety') and LEAVE THE QUERY EMPTY (when tags/type are set the free-text query is ignored — adding it would AND-match to nothing). To narrow within a tag, add more facet tags (e.g. heat:very_hot, use:container), not free text. Use memory_tags (optionally with a domain like 'home' or a prefix like 'crop') to discover the right facet first, then confirm it with a memory_recall that returns real notes.");
            instructions.AppendLine("Counting and listing: a recall result shows only a page of snippets but reports the full match count as `total`. Answer 'how many X' from `total`, not from the number of snippets shown. To enumerate every item, if `hasMore` is true call memory_recall again with a larger topK or the next offset until you have covered `total` before listing.");
        }

        if (_webSearchProvider is { IsConfigured: true } && context.EffectiveToolPolicy.AllowWebSearch)
        {
            instructions.AppendLine("Web search is available via web_search. It returns titles, urls and short snippets — NEVER full article text, so do not claim to have read a page. Cite the url behind any web-sourced claim; if the snippets do not actually support an answer, say that plainly instead of extrapolating from them.");
        }

        if (_scheduledAgentBridge is not null && context.EffectiveToolPolicy.AllowScheduledAgentRouting)
        {
            instructions.AppendLine();
            instructions.AppendLine("Scheduled background agents: the user has agents that wake on a schedule to research a mission. When the user says something clearly relevant to such an agent's mission (a new idea, preference, constraint or fact), route a concise note to that agent so its NEXT run picks it up: call list_scheduled_agents to get the exact id, then note_for_scheduled_agent(agentId, note) — for several agents if it fits more than one. Never invent an agent id, only route when the relevance is clear (do not forward small talk), and briefly tell the user what you noted and for which agent. To answer 'what did agent X find / what is it waiting on', use get_scheduled_agent_briefing. These do not need approval.");
        }

        return instructions.ToString();
    }

    private AIFunction CreateHomeAssistantActionProposalTool(
        AgentContext context,
        IReadOnlyCollection<HomeAssistantMcpItemInfo> confirmationRequiredTools)
    {
        Task<ConfirmationProposalResult> ProposeHomeAssistantMcpActionAsync(
            string toolName,
            string argumentsJson,
            string summary,
            string risk,
            CancellationToken cancellationToken)
        {
            var matchedTool = confirmationRequiredTools.FirstOrDefault(tool =>
                string.Equals(tool.Name, toolName, StringComparison.Ordinal));
            if (matchedTool is null)
            {
                return Task.FromResult(ConfirmationProposalResult.Rejected(
                    $"Не могу создать действие: MCP tool '{toolName}' недоступен как confirmation-required tool в текущей Home Assistant session."));
            }

            return _confirmationService!.ProposeAsync(
                new ConfirmationProposalRequest(
                    context,
                    HomeAssistantMcpActionExecutor.HomeAssistantMcpActionKind,
                    matchedTool.Name,
                    argumentsJson,
                    summary,
                    risk),
                cancellationToken);
        }

        return AIFunctionFactory.Create(
            (Func<string, string, string, string, CancellationToken, Task<ConfirmationProposalResult>>)ProposeHomeAssistantMcpActionAsync,
            name: "propose_home_assistant_mcp_action",
            description: "Creates a pending Home Assistant MCP control action. Use exact toolName and JSON object string argumentsJson. Available confirmation-required tools: "
                + FormatToolList(confirmationRequiredTools, maxTools: 20),
            serializerOptions: null);
    }

    private static string FormatToolList(
        IReadOnlyCollection<HomeAssistantMcpItemInfo> tools,
        int maxTools)
    {
        if (tools.Count == 0)
        {
            return "none";
        }

        var formattedTools = tools
            .Take(maxTools)
            .Select(tool => string.IsNullOrWhiteSpace(tool.Description)
                ? tool.Name
                : $"{tool.Name} ({Truncate(tool.Description, 100)})");
        var suffix = tools.Count > maxTools
            ? $" and {tools.Count - maxTools} more"
            : string.Empty;

        return string.Join("; ", formattedTools) + suffix;
    }

    private AIFunction CreateWebSearchTool()
    {
        async Task<string> SearchWebAsync(string query, int count, CancellationToken cancellationToken)
        {
            var response = await _webSearchProvider!.SearchAsync(query, count, cancellationToken);

            return JsonSerializer.Serialize(
                new
                {
                    available = response.IsAvailable,
                    query = response.Query,
                    reason = response.Reason,
                    count = response.Results.Count,
                    results = response.Results.Select(result => new
                    {
                        title = result.Title,
                        url = result.Url,
                        snippet = result.Description,
                        age = result.Age,
                    }),
                },
                ToolJsonOptions);
        }

        return AIFunctionFactory.Create(
            (Func<string, int, CancellationToken, Task<string>>)SearchWebAsync,
            name: "web_search",
            description: "Searches the public web and returns ranked results as title + url + a short snippet. "
                + "IMPORTANT: it returns SNIPPETS, not full page text — do not claim to have read an article in full. "
                + "Base every factual claim on what a snippet actually says and cite the url; if the snippets are too thin to answer, "
                + "say so plainly and suggest what to check manually instead of guessing. Arguments: query (what to search), "
                + "count (how many results, 1-20; use a small number unless you really need breadth). Read-only.",
            serializerOptions: null);
    }

    private AIFunction CreateListScheduledAgentsTool()
    {
        async Task<string> ListScheduledAgentsAsync(CancellationToken cancellationToken)
        {
            var agents = await _scheduledAgentBridge!.ListAsync(cancellationToken);
            return JsonSerializer.Serialize(
                new
                {
                    count = agents.Count,
                    agents = agents.Select(agent => new
                    {
                        id = agent.Id,
                        name = agent.Name,
                        mission = agent.Mission,
                        status = agent.Status,
                        nextRun = agent.NextRunUtc,
                    }),
                },
                ToolJsonOptions);
        }

        return AIFunctionFactory.Create(
            (Func<CancellationToken, Task<string>>)ListScheduledAgentsAsync,
            name: "list_scheduled_agents",
            description: "Lists the user's scheduled background agents (id, name, mission, status). Call this FIRST to see whether anything the user just said is relevant to a running agent's mission, and to get the exact agent id before routing a note. Read-only.",
            serializerOptions: null);
    }

    private AIFunction CreateNoteForScheduledAgentTool()
    {
        async Task<string> NoteForScheduledAgentAsync(string agentId, string note, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(note))
            {
                return JsonSerializer.Serialize(new { ok = false, reason = "agentId and note are both required." }, ToolJsonOptions);
            }

            var routed = await _scheduledAgentBridge!.RouteNoteAsync(agentId.Trim(), note.Trim(), cancellationToken);
            _logger.LogInformation(
                "Conversation agent routed a chat note to scheduled agent {AgentId}: success {Routed}.",
                agentId,
                routed);

            return JsonSerializer.Serialize(
                routed
                    ? new { ok = true, reason = (string?)null }
                    : new { ok = false, reason = (string?)"No scheduled agent with that id (call list_scheduled_agents first)." },
                ToolJsonOptions);
        }

        return AIFunctionFactory.Create(
            (Func<string, string, CancellationToken, Task<string>>)NoteForScheduledAgentAsync,
            name: "note_for_scheduled_agent",
            description: "Adds a short note to a scheduled agent's queue; it enters the context of that agent's NEXT scheduled run (it does NOT run the agent now). Use it when the user mentions something clearly relevant to an agent's mission (e.g. a new preference, constraint or idea). Arguments: agentId (from list_scheduled_agents — never invent it), note (a concise statement of the relevant fact/preference). You may call it for several agents if it fits more than one. After routing, briefly tell the user what you noted and for which agent. No approval needed.",
            serializerOptions: null);
    }

    private AIFunction CreateScheduledAgentBriefingTool()
    {
        async Task<string> GetScheduledAgentBriefingAsync(string agentId, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(agentId))
            {
                return JsonSerializer.Serialize(new { available = false, reason = "agentId is required." }, ToolJsonOptions);
            }

            var briefing = await _scheduledAgentBridge!.GetBriefingAsync(agentId.Trim(), cancellationToken);
            if (briefing is null)
            {
                return JsonSerializer.Serialize(new { available = false, reason = "No scheduled agent with that id." }, ToolJsonOptions);
            }

            return JsonSerializer.Serialize(
                new
                {
                    available = true,
                    id = briefing.Id,
                    name = briefing.Name,
                    hasRun = briefing.HasRun,
                    lastSummary = briefing.LastSummary,
                    openQuestions = briefing.OpenQuestions,
                    focus = briefing.Focus,
                    nextRun = briefing.NextRunUtc,
                    lastRun = briefing.LastRunUtc,
                },
                ToolJsonOptions);
        }

        return AIFunctionFactory.Create(
            (Func<string, CancellationToken, Task<string>>)GetScheduledAgentBriefingAsync,
            name: "get_scheduled_agent_briefing",
            description: "Returns a scheduled agent's latest state: last run summary, its open questions, current focus and next-run time. Use it when the user asks what an agent found or is waiting on. Report only what it returns; if hasRun is false, say the agent has not produced a briefing yet. Read-only.",
            serializerOptions: null);
    }

    private AIFunction CreateMemoryMcpStatusTool()
    {
        async Task<string> GetMemoryMcpStatusAsync(CancellationToken cancellationToken)
        {
            var result = await _memoryMcpClient!.DiscoverAsync(cancellationToken);
            return JsonSerializer.Serialize(new
            {
                configured = _memoryMcpOptions?.Value.IsConfigured ?? false,
                status = result.Status.ToString(),
                serverVersion = result.ServerVersion,
                toolCount = result.ToolCount,
                endpoint = result.EndpointUrl,
                storeType = _memoryMcpOptions?.Value.StoreType,
            }, ToolJsonOptions);
        }

        return AIFunctionFactory.Create(
            (Func<CancellationToken, Task<string>>)GetMemoryMcpStatusAsync,
            name: "memory_mcp_status",
            description: "Returns Memory MCP reachability, server version, tool count, and the active memory store type, without exposing the token.",
            serializerOptions: null);
    }

    private AIFunction CreateMemoryRecallTool(AgentContext context)
    {
        async Task<string> RecallMemoryAsync(
            string query,
            string tags,
            string type,
            string domain,
            string project,
            int topK,
            int offset,
            CancellationToken cancellationToken)
        {
            if (_memoryMcpClient is null)
            {
                return JsonSerializer.Serialize(new
                {
                    available = false,
                    reason = "Memory MCP is not configured.",
                }, ToolJsonOptions);
            }

            var tagFilter = ParseCommaSeparated(tags);
            var typeFilter = string.IsNullOrWhiteSpace(type) ? null : type.Trim();
            var hasStructuredFilter = tagFilter is not null || typeFilter is not null;

            // When structured filters (tags/type) are given, ignore the free-text query. notes_search
            // ANDs query tokens with the filter, so a noisy natural-language query ("количество сортов
            // перцев") AND-matches to nothing and zeroes out an otherwise-exact tag/type match. The
            // structured filter is precise and morphology-proof, so it wins.
            var builtQuery = (hasStructuredFilter || string.IsNullOrWhiteSpace(query))
                ? null
                : MemoryRecallQueryBuilder.Build(query);

            if (builtQuery is null && !hasStructuredFilter)
            {
                return JsonSerializer.Serialize(new
                {
                    available = true,
                    count = 0,
                    reason = "Provide at least one of: query (natural language), tags (e.g. crop:pepper), or type (e.g. seed_variety).",
                }, ToolJsonOptions);
            }

            // В фоне оставляем небольшие страницы: несколько параллельных recall иначе занимают весь контекст.
            var pageLimit = context.IsAutonomousResearch ? ConversationMemorySearchDefaultTopK : ConversationMemorySearchMaxTopK;
            var normalizedTopK = Math.Clamp(topK <= 0 ? ConversationMemorySearchDefaultTopK : topK, 1, pageLimit);
            var normalizedOffset = Math.Max(0, offset);
            try
            {
                // Structured search beats lexical for entity/inventory questions: tags (crop:pepper) and
                // type (seed_variety) are exact and morphology-proof, while the AND-only full-text index
                // misses on word forms. notes_search ANDs query tokens, so a free-text query is reduced
                // to content tokens with prefix matching (MemoryRecallQueryBuilder). query/tags/type are
                // all optional and combined when present.
                // HPA-054: по умолчанию НЕ ограничиваем домен — сервер ищет по всем доступным доменам, поэтому
                // агент видит и dev-проекты, и home. Домен/проект — опциональные сужения, если модель их передала.
                var searchArguments = new Dictionary<string, object?>
                {
                    ["limit"] = normalizedTopK,
                    ["offset"] = normalizedOffset,
                };

                var domainFilter = string.IsNullOrWhiteSpace(domain) ? null : domain.Trim();
                var projectFilter = string.IsNullOrWhiteSpace(project) ? null : project.Trim();

                if (domainFilter is not null)
                {
                    searchArguments["domain"] = domainFilter;
                }

                if (projectFilter is not null)
                {
                    searchArguments["project"] = projectFilter;
                }

                if (builtQuery is not null)
                {
                    searchArguments["query"] = builtQuery;
                }

                if (tagFilter is not null)
                {
                    searchArguments["tags"] = tagFilter;
                }

                if (typeFilter is not null)
                {
                    searchArguments["type"] = typeFilter;
                }

                var result = await _memoryMcpClient.CallToolAsync(
                    "notes_search",
                    searchArguments,
                    cancellationToken);

                // Surface the notes_search envelope's total/hasMore so the model answers "how many"
                // from `total` (not the count of visible snippets) and knows when to paginate.
                int? total = null;
                bool? hasMore = null;
                if (!string.IsNullOrWhiteSpace(result.Text))
                {
                    try
                    {
                        using var envelope = JsonDocument.Parse(result.Text);
                        var root = envelope.RootElement;
                        if (root.TryGetProperty("total", out var totalElement) && totalElement.TryGetInt32(out var totalValue))
                        {
                            total = totalValue;
                        }

                        if (root.TryGetProperty("hasMore", out var hasMoreElement)
                            && (hasMoreElement.ValueKind == JsonValueKind.True || hasMoreElement.ValueKind == JsonValueKind.False))
                        {
                            hasMore = hasMoreElement.GetBoolean();
                        }
                    }
                    catch (JsonException)
                    {
                        // Best-effort: if the envelope is not parseable, omit total/hasMore.
                    }
                }

                return JsonSerializer.Serialize(new
                {
                    available = true,
                    query = NormalizeSingleLine(query, maxLength: 240),
                    tags = tagFilter,
                    type = typeFilter,
                    topK = normalizedTopK,
                    offset = normalizedOffset,
                    total,
                    hasMore,
                    isError = result.IsError,
                    hits = result.Text,
                }, ToolJsonOptions);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "Memory MCP recall failed for run {CorrelationId}.", context.CorrelationId);
                return JsonSerializer.Serialize(new
                {
                    available = true,
                    error = $"Recall failed: {exception.GetType().Name}",
                }, ToolJsonOptions);
            }
        }

        return AIFunctionFactory.Create(
            (Func<string, string, string, string, string, int, int, CancellationToken, Task<string>>)RecallMemoryAsync,
            name: "memory_recall",
            description: "Searches the user's durable long-term memory (Memory MCP). BY DEFAULT it searches ALL of the user's memory across every domain (home: garden/pets/property; development: the user's software projects like 'memory-mcp' and 'ha-personal-agent'; kitchen; etc.) — so ALWAYS call this before answering anything about the user's notes, projects, or saved facts, and answer only from what it returns. Optional scoping: pass domain (e.g. 'development' or 'home') to restrict to one domain, and/or project (e.g. 'memory-mcp', 'ha-personal-agent') to focus on one project — use project to cut cross-project noise when the user names a specific project. Combine any of: query (natural language, e.g. 'dog feeding schedule'); tags (comma-separated facet tags, e.g. 'crop:pepper'); type (note type, e.g. 'seed_variety' or 'backlog_item'). For 'how many / which / list X' questions prefer tags and/or type (exact, morphology-proof) — call memory_tags first to discover a facet. When you pass tags or type, leave query empty (they AND with the query and would zero it out). topK is the page size (default 4, up to 25); offset paginates. The result's `total` is the full match count; `hasMore` means page again. If it returns nothing, say plainly that you found nothing and ask the user — NEVER invent projects, backlogs, facts, or numbers. Read-only.",
            serializerOptions: null);
    }

    private AIFunction CreateMemoryTagsTool()
    {
        async Task<string> ListMemoryTagsAsync(string prefix, string domain, CancellationToken cancellationToken)
        {
            if (_memoryMcpClient is null)
            {
                return JsonSerializer.Serialize(new { available = false, reason = "Memory MCP is not configured." }, ToolJsonOptions);
            }

            try
            {
                // HPA-055: используем scope-aware notes_tags, а НЕ глобальный scope-blind tags_list. tags_list
                // отдаёт фасеты по ВСЕМ доменам мимо авторизации, поэтому агент видел теги (feature:mining-rush и
                // т.п.), которые потом не мог достать через recall, и принимал их за «активные рабочие области».
                // notes_tags показывает только те фасеты, что реально доступны для чтения (и сужается доменом),
                // так что всё перечисленное здесь retrievable через memory_recall.
                var normalizedDomain = string.IsNullOrWhiteSpace(domain) ? null : domain.Trim();
                var arguments = normalizedDomain is null
                    ? null
                    : new Dictionary<string, object?> { ["domain"] = normalizedDomain };
                var result = await _memoryMcpClient.CallToolAsync("notes_tags", arguments, cancellationToken);
                var normalizedPrefix = string.IsNullOrWhiteSpace(prefix) ? null : prefix.Trim();
                return JsonSerializer.Serialize(new
                {
                    available = true,
                    domain = normalizedDomain,
                    prefix = normalizedPrefix,
                    isError = result.IsError,
                    tags = SelectFacetTags(result.Text, normalizedPrefix, limit: 50),
                }, ToolJsonOptions);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "Memory MCP tag listing failed.");
                return JsonSerializer.Serialize(new { available = true, error = $"Tag listing failed: {exception.GetType().Name}" }, ToolJsonOptions);
            }
        }

        return AIFunctionFactory.Create(
            (Func<string, string, CancellationToken, Task<string>>)ListMemoryTagsAsync,
            name: "memory_tags",
            description: "Lists facet tags in the user's long-term memory with their counts (most-used first), so you can then search precisely by tag. It is scope-aware: it only surfaces tags that actually exist in the memory you can read, so everything listed here is retrievable via memory_recall (never orient on a tag you can't then fetch). Pass an optional domain (e.g. 'home', 'kitchen', 'development') to list facets within one domain; omit it to see facets across all your domains. Pass an optional prefix (e.g. 'crop' → all crop:* tags) to filter. IMPORTANT: a tag and its count only tell you a facet EXISTS — they are NOT a finding or a 'work area'. To report or rely on anything behind a tag, call memory_recall with that tag and use the notes it actually returns. Read-only.",
            serializerOptions: null);
    }

    private static string[]? ParseCommaSeparated(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var items = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return items.Length == 0 ? null : items;
    }

    private static IReadOnlyList<object> SelectFacetTags(string? tagsJson, string? prefix, int limit)
    {
        if (string.IsNullOrWhiteSpace(tagsJson))
        {
            return Array.Empty<object>();
        }

        try
        {
            using var document = JsonDocument.Parse(tagsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Array.Empty<object>();
            }

            var hasPrefix = !string.IsNullOrWhiteSpace(prefix);
            var selected = new List<object>();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                // notes_tags is already sorted by count desc, so the first matches are the most-used.
                // With no prefix, surface only facet tags (those with a "value:" form) to skip noise.
                var include = hasPrefix
                    ? property.Name.StartsWith(prefix!, StringComparison.OrdinalIgnoreCase)
                    : property.Name.Contains(':');
                if (!include)
                {
                    continue;
                }

                var count = property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var value)
                    ? value
                    : 0;
                selected.Add(new { tag = property.Name, count });
                if (selected.Count >= limit)
                {
                    break;
                }
            }

            return selected;
        }
        catch (JsonException)
        {
            return Array.Empty<object>();
        }
    }

    private AIFunction CreateMemorySaveProposalTool(AgentContext context)
    {
        Task<ConfirmationProposalResult> ProposeMemorySaveAsync(
            string statement,
            string key,
            string tags,
            string summary,
            string risk,
            CancellationToken cancellationToken)
        {
            if (_confirmationService is null)
            {
                return Task.FromResult(ConfirmationProposalResult.Rejected("Confirmation service is not available."));
            }

            var normalizedStatement = NormalizeSingleLine(statement, maxLength: 600);
            if (string.IsNullOrWhiteSpace(normalizedStatement))
            {
                return Task.FromResult(ConfirmationProposalResult.Rejected("statement must be non-empty."));
            }

            var payloadJson = JsonSerializer.Serialize(new
            {
                statement = normalizedStatement,
                key = NormalizeSingleLine(key, maxLength: 80),
                tags = NormalizeSingleLine(tags, maxLength: 160),
            }, ToolJsonOptions);

            return _confirmationService.ProposeAsync(
                new ConfirmationProposalRequest(
                    context,
                    MemoryMcpSaveActionExecutor.MemoryMcpSaveActionKind,
                    $"memory_save:{context.ConversationKey}",
                    payloadJson,
                    string.IsNullOrWhiteSpace(summary)
                        ? $"Save durable memory: {Truncate(normalizedStatement, 80)}"
                        : NormalizeSingleLine(summary, maxLength: 200),
                    string.IsNullOrWhiteSpace(risk)
                        ? "A durable fact will be written to shared long-term memory (Memory MCP, domain home)."
                        : NormalizeSingleLine(risk, maxLength: 200)),
                cancellationToken);
        }

        return AIFunctionFactory.Create(
            (Func<string, string, string, string, string, CancellationToken, Task<ConfirmationProposalResult>>)ProposeMemorySaveAsync,
            name: "propose_memory_save",
            description: "Creates a pending confirmation to save a durable fact to long-term memory (Memory MCP). Arguments: statement, key (optional stable id), tags (comma-separated, optional), summary, risk. Requires explicit user approval via /approve.",
            serializerOptions: null);
    }

    private static string NormalizeSingleLine(string? value, int maxLength)
    {
        var normalized = (value ?? string.Empty)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Trim();
        if (normalized.Length <= maxLength)
        {
            return normalized;
        }

        return normalized[..maxLength];
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength
            ? value
            : value[..maxLength];
}
