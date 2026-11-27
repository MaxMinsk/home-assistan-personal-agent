using HaPersonalAgent.Agent;
using HaPersonalAgent.Autonomous;
using HaPersonalAgent.Configuration;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace HaPersonalAgent.Tests;

/// <summary>
/// Что: регрессия фонового отчёта при исчерпании раундов поиска.
/// Зачем: два живых запуска завершились пустой строкой и планом перед tool-call соответственно.
/// Как: реальный цикл MAF с локальными функциями и подставным клиентом воспроизводит ответы провайдера без сети.
/// </summary>
public class AutonomousReportTests
{
    [Theory]
    [InlineData("""{"summary":"Вакансия найдена."}""", false)]
    [InlineData("", false)]
    [InlineData("Ещё один поиск", true)]
    public async Task Last_tool_round_synthesizes_from_bounded_evidence_and_excludes_progress(string finalText, bool requestedTool)
    {
        const string url = "https://example.org/jobs/42";
        const string mission = "Исследуй вакансии и верни JSON со сводкой.";
        var calls = 0;
        var model = new ScriptedClient((messages, options) =>
        {
            if (++calls == 1)
            {
                Assert.NotEmpty(options!.Tools!);
                return new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new TextContent("Теперь поищу вакансии"),
                    new FunctionCallContent("a", "memory_recall"),
                    new FunctionCallContent("b", "web_search"),
                ]));
            }

            Assert.Equal(2, calls);
            Assert.Empty(options!.Tools ?? []);
            Assert.Contains(messages, m => m.Text == mission);
            Assert.DoesNotContain(messages, m => m.Role == ChatRole.Tool || m.Role == ChatRole.Assistant);
            var evidence = messages.Last().Text;
            Assert.Contains(url, evidence);
            Assert.Contains("web_search", evidence);
            Assert.Contains("memory_recall", evidence);
            Assert.True(evidence.Length < 25_000);
            var final = new ChatMessage(ChatRole.Assistant, finalText);
            if (requestedTool)
            {
                final.Contents.Add(new FunctionCallContent("c", "web_search"));
            }

            return new ChatResponse(final);
        });
        using var loop = new FunctionInvokingChatClient(new AutonomousReportChatClient(model)) { MaximumIterationsPerRequest = 1 };
        var agent = loop.AsAIAgent(tools: [
            AIFunctionFactory.Create(() => new string('я', 100_000), "memory_recall"),
            AIFunctionFactory.Create(() => url, "web_search"),
        ]);
        var response = await agent.RunAsync(mission);
        var result = AgentRuntimeResultFactory.CreateSuccessResponse(
            AgentContext.Create(transport: AutonomousAgentRunner.TransportName),
            AgentRuntimeHealth.Configured(new LlmOptions()), response, new CompactionRunDiagnostics().Snapshot());

        Assert.Equal(2, calls);
        Assert.Equal(requestedTool ? "" : finalText, result.Text);
    }

    [Theory]
    [InlineData("""{"summary":"Готово"}""", 1)]
    [InlineData("", 2)]
    [InlineData("Теперь поищу", 2)]
    public async Task Early_final_response_only_needs_recovery_when_report_is_missing(string initial, int expectedCalls)
    {
        var calls = 0;
        using var client = new AutonomousReportChatClient(new ScriptedClient((_, options) =>
        {
            if (++calls == 1)
            {
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, initial));
            }

            Assert.Null(options!.Tools);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"summary":"Готово"}"""));
        }));

        var result = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Миссия")]);
        Assert.Equal(expectedCalls, calls);
        Assert.Equal("""{"summary":"Готово"}""", result.Text);
    }

    /// <summary>Подставной провайдер пошагово проверяет запросы синхронного по форме фонового цикла.</summary>
    private sealed class ScriptedClient(Func<IEnumerable<ChatMessage>, ChatOptions?, ChatResponse> reply) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => Task.FromResult(reply(messages, options));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
