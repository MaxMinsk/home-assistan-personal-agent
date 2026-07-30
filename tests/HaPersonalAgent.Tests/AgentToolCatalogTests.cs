using HaPersonalAgent.Agent;
using HaPersonalAgent.Configuration;
using HaPersonalAgent.HomeAssistant;
using HaPersonalAgent.Memory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace HaPersonalAgent.Tests;

/// <summary>
/// Что: unit-тесты tool catalog после декомпозиции AgentRuntime.
/// Зачем: гарантирует, что rules включения tools/instructions проверяются отдельно от orchestration.
/// Как: валидирует no-tools и tool-enabled сценарии на минимальном наборе зависимостей.
/// </summary>
public class AgentToolCatalogTests
{
    [Fact]
    public void CreateTools_returns_empty_for_no_tools_profile()
    {
        var catalog = new AgentToolCatalog(
            new AgentStatusTool(CreateStatusProvider()),
            NullLogger<AgentToolCatalog>.Instance);
        var executionPlan = CreatePlan(LlmExecutionProfile.PureChat);
        var context = AgentContext.Create();
        var toolSet = HomeAssistantMcpAgentToolSet.Unavailable(
            HomeAssistantMcpStatus.NotConfigured,
            "disabled");

        var tools = catalog.CreateTools(
            context,
            executionPlan,
            toolSet);

        Assert.Empty(tools);
    }

    [Fact]
    public void CreateTools_includes_status_for_tool_enabled_profile()
    {
        var catalog = new AgentToolCatalog(
            new AgentStatusTool(CreateStatusProvider()),
            NullLogger<AgentToolCatalog>.Instance);
        var executionPlan = CreatePlan(LlmExecutionProfile.ToolEnabled);
        var context = AgentContext.Create();
        var toolSet = HomeAssistantMcpAgentToolSet.Available(
            Array.Empty<Microsoft.Extensions.AI.AIFunction>(),
            Array.Empty<HomeAssistantMcpItemInfo>(),
            totalToolCount: 0,
            ownsSession: null);

        var tools = catalog.CreateTools(
            context,
            executionPlan,
            toolSet);

        Assert.Single(tools);
        Assert.Equal("status", tools[0].Name);
    }

    [Fact]
    public void CreateInstructions_contains_no_tools_guidance_for_pure_chat()
    {
        var catalog = new AgentToolCatalog(
            new AgentStatusTool(CreateStatusProvider()),
            NullLogger<AgentToolCatalog>.Instance);
        var executionPlan = CreatePlan(LlmExecutionProfile.PureChat);
        var context = AgentContext.Create();
        var toolSet = HomeAssistantMcpAgentToolSet.Unavailable(
            HomeAssistantMcpStatus.NotConfigured,
            "disabled");

        var instructions = catalog.CreateInstructions(
            context,
            executionPlan,
            toolSet);

        Assert.Contains("no-tools profile", instructions, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreateInstructions_injects_current_utc_datetime()
    {
        var catalog = new AgentToolCatalog(
            new AgentStatusTool(CreateStatusProvider()),
            NullLogger<AgentToolCatalog>.Instance);
        var executionPlan = CreatePlan(LlmExecutionProfile.ToolEnabled);
        var context = AgentContext.Create();
        var toolSet = HomeAssistantMcpAgentToolSet.Available(
            Array.Empty<Microsoft.Extensions.AI.AIFunction>(),
            Array.Empty<HomeAssistantMcpItemInfo>(),
            totalToolCount: 0,
            ownsSession: null);

        var instructions = catalog.CreateInstructions(
            context,
            executionPlan,
            toolSet);

        Assert.Contains("Current date/time (UTC)", instructions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Memory_recall_searches_all_domains_by_default_and_narrows_when_domain_or_project_given()
    {
        // HPA-054: recall больше не прибит к домену "home" — по умолчанию ищет по всем, а domain/project сужают.
        var memory = new CapturingMemoryClient();
        var catalog = new AgentToolCatalog(
            new AgentStatusTool(CreateStatusProvider()),
            NullLogger<AgentToolCatalog>.Instance,
            memoryMcpClient: memory,
            memoryMcpOptions: Microsoft.Extensions.Options.Options.Create(
                new MemoryMcpOptions { Endpoint = "https://memory.example/mcp", Token = "t" }));

        var tools = catalog.CreateTools(
            AgentContext.Create(),
            CreatePlan(LlmExecutionProfile.ToolEnabled),
            HomeAssistantMcpAgentToolSet.Unavailable(HomeAssistantMcpStatus.NotConfigured, "disabled"));
        var recall = tools.OfType<AIFunction>().Single(tool => tool.Name == "memory_recall");

        // По умолчанию (без domain) — ни domain, ни project в notes_search, значит поиск кросс-доменный.
        await recall.InvokeAsync(new AIFunctionArguments
        {
            ["query"] = "memory mcp project",
            ["tags"] = string.Empty,
            ["type"] = string.Empty,
            ["domain"] = string.Empty,
            ["project"] = string.Empty,
            ["topK"] = 5,
            ["offset"] = 0,
        });
        Assert.Equal("notes_search", memory.LastToolName);
        Assert.False(memory.LastArguments!.ContainsKey("domain"));
        Assert.False(memory.LastArguments.ContainsKey("project"));

        // С явными domain/project — сужение попадает в запрос.
        await recall.InvokeAsync(new AIFunctionArguments
        {
            ["query"] = "backlog",
            ["tags"] = string.Empty,
            ["type"] = string.Empty,
            ["domain"] = "development",
            ["project"] = "memory-mcp",
            ["topK"] = 5,
            ["offset"] = 0,
        });
        Assert.Equal("development", memory.LastArguments!["domain"]);
        Assert.Equal("memory-mcp", memory.LastArguments["project"]);
    }

    [Fact]
    public async Task Memory_tags_uses_scope_aware_notes_tags_not_the_global_tags_list()
    {
        // HPA-055: memory_tags больше НЕ зовёт scope-blind tags_list (он отдавал теги мимо авторизации, которые
        // потом нельзя достать через recall) — только scope-aware notes_tags, с опциональным сужением по домену.
        var memory = new CapturingMemoryClient();
        var catalog = new AgentToolCatalog(
            new AgentStatusTool(CreateStatusProvider()),
            NullLogger<AgentToolCatalog>.Instance,
            memoryMcpClient: memory,
            memoryMcpOptions: Microsoft.Extensions.Options.Options.Create(
                new MemoryMcpOptions { Endpoint = "https://memory.example/mcp", Token = "t" }));

        var tools = catalog.CreateTools(
            AgentContext.Create(),
            CreatePlan(LlmExecutionProfile.ToolEnabled),
            HomeAssistantMcpAgentToolSet.Unavailable(HomeAssistantMcpStatus.NotConfigured, "disabled"));
        var memoryTags = tools.OfType<AIFunction>().Single(tool => tool.Name == "memory_tags");

        // Без домена — notes_tags без аргумента domain (кросс-доменно, но в пределах доступного для чтения).
        await memoryTags.InvokeAsync(new AIFunctionArguments { ["prefix"] = string.Empty, ["domain"] = string.Empty });
        Assert.Equal("notes_tags", memory.LastToolName);
        Assert.True(memory.LastArguments is null || !memory.LastArguments.ContainsKey("domain"));

        // С доменом — сужение попадает в запрос.
        await memoryTags.InvokeAsync(new AIFunctionArguments { ["prefix"] = "crop", ["domain"] = "home" });
        Assert.Equal("notes_tags", memory.LastToolName);
        Assert.Equal("home", memory.LastArguments!["domain"]);
    }

    private sealed class CapturingMemoryClient : IMemoryMcpClient
    {
        public string? LastToolName { get; private set; }

        public IReadOnlyDictionary<string, object?>? LastArguments { get; private set; }

        public Task<MemoryMcpDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken) =>
            Task.FromResult(MemoryMcpDiscoveryResult.Reachable("https://memory.example/mcp", "0.58.0", 49));

        public Task<MemoryMcpToolResult> CallToolAsync(
            string toolName,
            IReadOnlyDictionary<string, object?>? arguments,
            CancellationToken cancellationToken)
        {
            LastToolName = toolName;
            LastArguments = arguments;
            return Task.FromResult(new MemoryMcpToolResult(false, "{\"items\":[],\"total\":0,\"hasMore\":false}", null));
        }
    }

    private static LlmExecutionPlan CreatePlan(LlmExecutionProfile profile) =>
        new(
            profile,
            new LlmProviderCapabilities(
                ProviderKey: "test-provider",
                SupportsTools: true,
                SupportsStreaming: true,
                SupportsReasoning: false,
                RequiresReasoningContentRoundTripForToolCalls: false,
                SupportsReasoningContentRoundTrip: false,
                SupportsExplicitThinkingEnable: false,
                ThinkingControlStyle: LlmThinkingControlStyle.None),
            LlmThinkingModes.Auto,
            LlmEffectiveThinkingMode.ProviderDefault,
            "test");

    private static ConfigurationStatusProvider CreateStatusProvider() =>
        new(
            Microsoft.Extensions.Options.Options.Create(new AgentOptions()),
            Microsoft.Extensions.Options.Options.Create(new TelegramOptions()),
            Microsoft.Extensions.Options.Options.Create(new LlmOptions { ApiKey = "configured" }),
            Microsoft.Extensions.Options.Options.Create(new HomeAssistantOptions()),
            Microsoft.Extensions.Options.Options.Create(new MemoryMcpOptions()));
}
