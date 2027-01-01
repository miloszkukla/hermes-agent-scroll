using Hermes.Core;

namespace Hermes.Runtime.Tests;

public sealed class AgentLoopTests
{
    private static readonly ChatMessage[] Prompt = [new("system", "fixed"), new("user", "do this")];
    private static readonly ToolDefinition[] Tools = [new("read_file", "Read", """{"type":"object"}""")];
    private static readonly ToolCall Read = new("id", "read_file", """{"path":"file.md"}""");
    private static readonly ChatMessage Final = new("assistant", "Done");

    [Fact]
    public async Task PersistsBeforeExecutionAndProjectsOnlyTheNextRequest()
    {
        var order = new List<string>();
        var context = new List<IReadOnlyList<ChatMessage>>();
        var stored = new List<ChatMessage>();
        var progress = new List<string>();
        var usage = new List<TokenUsage>();
        var provider = new ScriptedProvider(new ChatMessage("assistant", "Reading", [Read]), Final);

        var final = await new AgentLoop(provider).RunAsync(Prompt, Tools,
            (call, _) =>
            {
                order.Add("execute");
                Assert.Equal(Read, call);
                return Task.FromResult(new ToolResult("from disk"));
            },
            row =>
            {
                order.Add(row.Role);
                stored.Add(row);
                return Task.CompletedTask;
            },
            progress.Add,
            (rows, _) =>
            {
                context.Add(rows);
                return Task.FromResult<IReadOnlyList<ChatMessage>>([.. rows.Skip(1)]);
            },
            usage.Add,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["assistant", "execute", "tool", "assistant"], order);
        Assert.Equal(["Reading", "Done"], progress);
        Assert.Equal([new TokenUsage(1, 2), new TokenUsage(1, 2)], usage);
        Assert.Equal(Final, final);
        Assert.Equal(Prompt, context[0]);
        Assert.Equal([.. Prompt, stored[0], stored[1]], context[1]);
        Assert.Equal([Prompt[1], stored[0], stored[1]], provider.Requests[1]);
        Assert.Equal(new("tool", "from disk", ToolCallId: "id", ToolName: "read_file"), stored[1]);
    }

    [Fact]
    public async Task FailedInitialWritePreventsAnyToolEffect()
    {
        int effects = 0;
        var provider = new ScriptedProvider(new ChatMessage("assistant", "", [Read]));
        await Assert.ThrowsAsync<IOException>(() => new AgentLoop(provider).RunAsync(Prompt, Tools,
            (_, _) => { effects++; return Task.FromResult(new ToolResult("called")); },
            _ => throw new IOException("out of space"), _ => { },
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(0, effects);
        Assert.Single(provider.Requests);
    }

    [Fact]
    public async Task FailedResultWritePreventsSubsequentEffects()
    {
        var effects = new List<string>();
        var provider = new ScriptedProvider(new ChatMessage("assistant", "", [Read, new("second", "read_file", "{}")]));
        await Assert.ThrowsAsync<IOException>(() => new AgentLoop(provider).RunAsync(Prompt, Tools,
            (call, _) => { effects.Add(call.Id); return Task.FromResult(new ToolResult("called")); },
            row => row.Role == "tool" ? throw new IOException("miss") : Task.CompletedTask,
            _ => { }, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(["id"], effects);
    }

    [Fact]
    public async Task MixedBatchRepairsIdsAndExecutesOnlyValidUniqueCalls()
    {
        var provider = new ScriptedProvider(new ChatMessage("assistant", "",
        [
            Read, Read with { Id = "repeat" }, new("id", "unknown", "{}"),
            new("", "read_file", ""), new("malformed", "read_file", "{"), new("scalar", "read_file", "123")
        ]), Final);
        var invoked = new List<ToolCall>();
        var stored = new List<ChatMessage>();
        await new AgentLoop(provider).RunAsync(Prompt, Tools,
            (call, _) => { invoked.Add(call); return Task.FromResult(new ToolResult("ok")); },
            row => { stored.Add(row); return Task.CompletedTask; }, _ => { },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, invoked.Count);
        Assert.Equal("{}", invoked[1].Arguments);
        var ids = stored.First().ToolCalls!.Select(c => c.Id).ToArray();
        Assert.Equal(5, ids.Length);
        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.DoesNotContain("", ids);
        var results = stored.Where(row => row.Role == "tool").ToArray();
        Assert.Equal(ids, results.Select(r => r.ToolCallId));
        Assert.Equal([false, true, false, true, true], results.Select(r => r.IsError));
    }

    [Fact]
    public async Task EquivalentSameRoundCallsAreExecutedAndRecordedOnce()
    {
        var initial = new ToolCall("first", "read_file", """{"path":"a","limit":4}""");
        var reordered = new ToolCall("second", "read_file", """{ "limit":4, "path":"a" }""");
        var provider = new ScriptedProvider(new ChatMessage("assistant", "", [initial, reordered]), Final);
        var executed = new List<ToolCall>();
        var stored = new List<ChatMessage>();
        await new AgentLoop(provider).RunAsync(Prompt, Tools,
            (call, _) => { executed.Add(call); return Task.FromResult(new ToolResult("ok")); },
            row => { stored.Add(row); return Task.CompletedTask; }, _ => { },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(initial, Assert.Single(executed));
        Assert.Equal(initial, Assert.Single(stored.First().ToolCalls!));
        Assert.Equal("first", Assert.Single(stored, row => row.Role == "tool").ToolCallId);
    }

    [Fact]
    public async Task CancellationClosesAllPendingPairsAndStopsTheNextCall()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var provider = new ScriptedProvider(new ChatMessage("assistant", "", [Read, new("second", "read_file", "{}")]));
        var stored = new List<ChatMessage>();
        var invoked = new List<ToolCall>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new AgentLoop(provider).RunAsync(Prompt, Tools,
            (call, token) =>
            {
                invoked.Add(call);
                cts.Cancel();
                return Task.FromCanceled<ToolResult>(token);
            },
            row => { stored.Add(row); return Task.CompletedTask; }, _ => { },
            cancellationToken: cts.Token));

        Assert.Equal([Read], invoked);
        Assert.Equal(["id", "second"], stored.Skip(1).Select(r => r.ToolCallId));
        Assert.All(stored.Skip(1), r => Assert.True(r.IsError));
        Assert.Single(provider.Requests);
    }

    [Fact]
    public async Task FailedStreamsKeepVisibleTextAndNeverExecutePartialCalls()
    {
        var stored = new List<ChatMessage>();
        var provider = new ScriptedProvider(new ChatMessage("assistant", "part", [Read])) { FailAfterText = true };
        int invoked = 0;
        await Assert.ThrowsAsync<IOException>(() => new AgentLoop(provider).RunAsync(Prompt, Tools,
            (_, _) => { invoked++; return Task.FromResult(new ToolResult("unexpected")); },
            row => { stored.Add(row); return Task.CompletedTask; }, _ => { },
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(0, invoked);
        Assert.Equal(new("assistant", "part", IsError: true), Assert.Single(stored));
    }

    [Fact]
    public async Task ToolExceptionsDoNotEchoSecretsAndAllowRecovery()
    {
        var provider = new ScriptedProvider(new ChatMessage("assistant", "", [Read]), Final);
        await new AgentLoop(provider).RunAsync(Prompt, Tools,
            (_, _) => throw new InvalidOperationException("private credential"),
            _ => Task.CompletedTask, _ => { }, cancellationToken: TestContext.Current.CancellationToken);

        var error = provider.Requests[1][^1];
        Assert.True(error.IsError);
        Assert.DoesNotContain("private credential", error.Content);
        Assert.Equal("id", error.ToolCallId);
    }

    [Fact]
    public async Task OneFinalRequestWithoutToolsWhenBudgetIsExhausted()
    {
        var provider = new ScriptedProvider(new ChatMessage("assistant", "", [Read]), Final);
        var stored = new List<ChatMessage>();
        await new AgentLoop(provider).RunAsync(Prompt, Tools, (_, _) => Task.FromResult(new ToolResult("ok")),
            row => { stored.Add(row); return Task.CompletedTask; }, _ => { },
            maxIterations: 1, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([1, 0], provider.ToolCounts);
        Assert.Equal("user", provider.Requests[1][^1].Role);
        Assert.Equal(["assistant", "tool", "assistant"], stored.Select(row => row.Role));
    }

    [Fact]
    public async Task ThreeInvalidBatchesEndToolUse()
    {
        var invalid = new ChatMessage("assistant", "", [Read with { Name = "disabled" }]);
        var provider = new ScriptedProvider(invalid, invalid, invalid, Final);
        int invoked = 0;
        await new AgentLoop(provider).RunAsync(Prompt, Tools,
            (_, _) => { invoked++; return Task.FromResult(new ToolResult("unexpected")); },
            _ => Task.CompletedTask, _ => { }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, invoked);
        Assert.Equal([1, 1, 1, 0], provider.ToolCounts);
        Assert.Equal(3, provider.Requests[3].Count(r => r.Role == "tool" && r.IsError));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(3, 3)]
    public async Task SignalsOnlyForcedWrapUpBeforeTheFinalRequest(int toolRounds, int expectedBoundary)
    {
        var call = toolRounds == 3 ? Read with { Name = "disabled" } : Read;
        var provider = new ScriptedProvider([.. Enumerable.Repeat(new ChatMessage("assistant", "", [call]), toolRounds), Final]);
        var boundaries = new List<int>();
        await new AgentLoop(provider).RunAsync(Prompt, toolRounds == 0 ? [] : Tools,
            (_, _) => Task.FromResult(new ToolResult("ok")), _ => Task.CompletedTask, _ => { },
            maxIterations: toolRounds == 1 ? 1 : 25, cancellationToken: TestContext.Current.CancellationToken,
            onWrapUp: () => boundaries.Add(provider.Requests.Count));

        if (expectedBoundary == 0) Assert.Empty(boundaries);
        else Assert.Equal(expectedBoundary, Assert.Single(boundaries));
        Assert.Equal(0, provider.ToolCounts[^1]);
    }

    [Fact]
    public async Task NoAdditionalToolsAfterGraceCall()
    {
        var row = new ChatMessage("assistant", "", [Read]);
        var provider = new ScriptedProvider(row, row);
        int invoked = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AgentLoop(provider).RunAsync(Prompt, Tools,
            (_, _) => { invoked++; return Task.FromResult(new ToolResult("ok")); },
            _ => Task.CompletedTask, _ => { }, maxIterations: 1, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(1, invoked);
        Assert.Equal([1, 0], provider.ToolCounts);
    }

    private sealed class ScriptedProvider(params ChatMessage[] replies) : IChatProvider
    {
        public readonly List<IReadOnlyList<ChatMessage>> Requests = [];
        public readonly List<int> ToolCounts = [];
        public bool FailAfterText { get; init; }

        public Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition> tools,
            Action<string> onText, Action<TokenUsage>? onUsage = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reply = replies[Requests.Count];
            Requests.Add(messages);
            ToolCounts.Add(tools.Count);
            if (reply.Content != "")
                onText(reply.Content);
            if (FailAfterText)
                throw new IOException();
            onUsage?.Invoke(new(1, 2));
            return Task.FromResult(reply);
        }
    }
}
