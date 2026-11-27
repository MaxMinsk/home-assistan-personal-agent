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
        using var loop = new FunctionInvokingChatClient(new AutonomousReportChatClient(model, model, streamReport: false)) { MaximumIterationsPerRequest = 1 };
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
        var model = new ScriptedClient((_, options) =>
        {
            if (++calls == 1)
            {
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, initial));
            }

            Assert.Null(options!.Tools);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"summary":"Готово"}"""));
        });
        using var client = new AutonomousReportChatClient(model, model, streamReport: false);

        var result = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Миссия")]);
        Assert.Equal(expectedCalls, calls);
        Assert.Equal("""{"summary":"Готово"}""", result.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Streamed_report_uses_a_separate_client_and_preserves_cancellation(bool interrupted)
    {
        var mainCalls = 0;
        using var caller = new CancellationTokenSource();
        var research = new ScriptedClient((_, _) =>
        {
            mainCalls++;
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, ""));
        });
        async IAsyncEnumerable<ChatResponseUpdate> Stream(
            ChatOptions? options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Assert.Null(options!.Tools);
            Assert.Equal(2048, options.MaxOutputTokens);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "{\"summary\":");
            await Task.Yield();
            if (interrupted)
            {
                caller.Cancel();
                ct.ThrowIfCancellationRequested();
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "\"Готово\"}");
        }
        using var final = new ScriptedClient((_, _) => throw new InvalidOperationException("Unexpected buffered request"), Stream);
        using var client = new AutonomousReportChatClient(research, final, true);
        var task = client.GetResponseAsync([new ChatMessage(ChatRole.User, "Миссия")], cancellationToken: caller.Token);
        if (interrupted)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }
        else
        {
            Assert.Equal("""{"summary":"Готово"}""", (await task).Text);
        }
        Assert.Equal(1, mainCalls);
    }

    [Fact]
    public async Task Report_transport_timeout_is_explained_and_does_not_restart_research()
    {
        var calls = 0;
        var provider = new ScriptedClient((_, _) =>
        {
            calls++;
            throw new TaskCanceledException("Transport timeout");
        });
        using var client = new AutonomousReportChatClient(provider, provider, false);
        var history = new ChatMessage[] {
            new(ChatRole.User, "Миссия"),
            new(ChatRole.Tool, [new FunctionResultContent("a", "Найден источник")]),
        };
        var error = await Assert.ThrowsAsync<TimeoutException>(() => client.GetResponseAsync(history));
        Assert.Contains("итогового отчёта", error.Message);
        Assert.Equal(1, calls);
    }

    /// <summary>Подставной провайдер пошагово проверяет запросы синхронного по форме фонового цикла.</summary>
    private sealed class ScriptedClient(Func<IEnumerable<ChatMessage>, ChatOptions?, ChatResponse> reply,
        Func<ChatOptions?, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>? stream = null) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => Task.FromResult(reply(messages, options));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => stream?.Invoke(options, cancellationToken) ?? throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
