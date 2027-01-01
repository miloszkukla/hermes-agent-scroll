using Hermes.Core;

namespace Hermes.Runtime.Tests;

public sealed class ToolLoopGuardTests
{
    private sealed class Repeating(params ToolCall[] calls) : IChatProvider
    {
        internal readonly List<IReadOnlyList<ChatMessage>> Requests = [];
        internal readonly List<ToolCall> Executed = [];
        internal readonly List<ChatMessage> Stored = [];

        public Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools, Action<string> onText, Action<TokenUsage>? onUsage = null,
            CancellationToken cancellationToken = default)
        {
            int index = Requests.Count;
            Requests.Add(messages);
            return Task.FromResult(index == calls.Length ? new ChatMessage("assistant", "Done") :
                new ChatMessage("assistant", "", [calls[index]]));
        }

        internal Task<ChatMessage> Run(Func<ToolCall, ToolResult>? answer = null,
            Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<IReadOnlyList<ChatMessage>>>? select = null)
        {
            var definitions = calls.Select(c => c.Name).Distinct().Select(n => new ToolDefinition(n, n, "{}")).ToArray();
            return new AgentLoop(this).RunAsync([new("user", "Check progress")], definitions,
                (call, _) =>
                {
                    Executed.Add(call);
                    return Task.FromResult(answer?.Invoke(call) ?? new ToolResult("same"));
                }, row => { Stored.Add(row); return Task.CompletedTask; }, _ => { }, select,
                maxIterations: 100, cancellationToken: TestContext.Current.CancellationToken);
        }
    }

    private static ToolCall[] Reads(int count) => Enumerable.Range(1, count).Select(i =>
        new ToolCall(i.ToString(), "read_file", i % 2 == 0 ? """{"path":"a","limit":4}""" :
            """{ "limit":4, "path":"a" }""")).ToArray();

    [Fact]
    public async Task RepeatedReadUsesSemanticArgumentIdentityAndKeepsDurableRowsUnmodified()
    {
        var scenario = new Repeating(Reads(6));
        await scenario.Run();
        Assert.Equal(5, scenario.Executed.Count);
        var results = scenario.Stored.Where(m => m.Role == "tool").ToArray();
        Assert.Equal(6, results.Length);
        Assert.All(results.Take(5), m => Assert.Equal("same", m.Content));
        Assert.Contains("identical", scenario.Requests[2].Last().Content);
        Assert.True(results.Last().IsError);
        Assert.Contains("\"executed\":false", results.Last().Content);
    }

    [Fact]
    public async Task RemovedContextMakesAReadNecessaryAgain()
    {
        var scenario = new Repeating(Reads(6));
        await scenario.Run(select: (rows, _) => Task.FromResult<IReadOnlyList<ChatMessage>>([rows.First()]));
        Assert.Equal(6, scenario.Executed.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProgressResetsReadAndFailureCounts(bool fail)
    {
        var scenario = new Repeating([.. Reads(5), new("edit", "patch", "{}"), .. Reads(1)]);
        await scenario.Run(call => new ToolResult("same", fail && call.Name == "read_file"));
        Assert.Equal(7, scenario.Executed.Count);
        Assert.Equal("read_file", scenario.Executed.Last().Name);
    }

    [Fact]
    public async Task AlternatingCycleProducesHintWithoutSuppressingTheTurn()
    {
        var scenario = new Repeating(Enumerable.Range(0, 6)
            .Select(i => new ToolCall(i.ToString(), "read_file", i % 2 == 0 ? """{"path":"a"}""" : """{"path":"b"}""")).ToArray());
        var result = await scenario.Run();
        Assert.Equal(6, scenario.Executed.Count);
        Assert.Contains("cycle of 2 calls", scenario.Requests.Last().Last().Content);
        Assert.Equal("Done", result.Content);
    }

    [Theory]
    [InlineData("job_poll")]
    [InlineData("worker_get_result")]
    [InlineData("process_manage")]
    public async Task SuccessfulPollingMayRepeatWithoutWarnings(string name)
    {
        var scenario = new Repeating(Reads(8).Select(call => call with { Name = name }).ToArray());
        await scenario.Run();
        Assert.Equal(8, scenario.Executed.Count);
        Assert.DoesNotContain(scenario.Requests.SelectMany(rows => rows), row => row.Content.Contains("[Hermes]"));
    }

    [Fact]
    public async Task ExactFailuresDoNotAllowUnlimitedRetries()
    {
        var scenario = new Repeating(Reads(6));
        await scenario.Run(call => new ToolResult("Missing " + call.Id, IsError: true));
        Assert.Equal(5, scenario.Executed.Count);
        Assert.Contains("failed five times", scenario.Stored[^2].Content);
    }

    [Theory]
    [InlineData("web_search")]
    [InlineData("delegate_task")]
    public async Task ExpensiveToolsHaveIndependentPerTurnLimits(string name)
    {
        var scenario = new Repeating(Enumerable.Range(0, 51)
            .Select(i => new ToolCall(i.ToString(), name, "{\"query\":" + i + "}")).ToArray());
        var result = await scenario.Run();
        Assert.Equal(50, scenario.Executed.Count);
        Assert.True(scenario.Stored[^2].IsError);
        Assert.Contains("50", scenario.Stored[^2].Content);
        Assert.Equal("Done", result.Content);
    }
}
