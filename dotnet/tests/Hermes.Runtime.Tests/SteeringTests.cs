using Hermes.Core;

namespace Hermes.Runtime.Tests;

public sealed class SteeringTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Model(Func<IReadOnlyList<ChatMessage>, ChatMessage> response) : IChatProvider
    {
        public Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools, Action<string> onText, Action<TokenUsage>? onUsage = null,
            CancellationToken cancellationToken = default) => Task.FromResult(response(messages));
    }

    private static Task<ToolResult> NoCalls(ToolCall _, CancellationToken token) =>
        throw new InvalidOperationException("No tools were expected.");

    [Fact]
    public void WithdrawOnlyBeforeCommitAndOnlyOnCorrectTurn()
    {
        using var inbox = new TurnSteering();
        using var other = new TurnSteering();
        Assert.True(inbox.TrySubmit("Amend", out var receipt));
        Assert.False(other.TryWithdraw(receipt));
        Assert.True(inbox.TryWithdraw(receipt));
        Assert.True(receipt.IsCompletedSuccessfully);
        Assert.False(inbox.TryWithdraw(receipt));
    }

    [Fact]
    public async Task IdleQueueIsBoundedAndClosingReturnsOutstandingInputs()
    {
        using var inbox = new TurnSteering();
        Assert.False(inbox.TrySubmit("  ", out _));
        Assert.False(inbox.TrySubmit(new string('x', 262145), out _));
        var pending = new List<Task<ChatMessage?>>();
        for (int i = 0; i < 24; i++)
        {
            Assert.True(inbox.TrySubmit("input " + i, out var receipt));
            pending.Add(receipt);
        }
        Assert.False(inbox.TrySubmit("extra", out _));
        inbox.Dispose();
        Assert.All(await Task.WhenAll(pending).WaitAsync(Token), Assert.Null);
        Assert.False(inbox.TrySubmit("late", out _));
    }

    [Fact]
    public async Task ToolCallsCannotBeSplitByAUserCorrection()
    {
        using var inbox = new TurnSteering();
        var rows = new List<ChatMessage>();
        Task<ChatMessage?>? receipt = null;
        var model = new Model(messages =>
        {
            if (messages.Count == 1) return new("assistant", "", [new("a", "echo", "{}"), new("b", "echo", """{"i":1}""")]);
            Assert.Equal(["user", "assistant", "tool", "tool", "user"], messages.Select(m => m.Role));
            Assert.Equal("adjust", messages[^1].Content);
            return new("assistant", "changed");
        });
        var result = await new AgentLoop(model).RunAsync([new("user", "work")], [new("echo", "", "{}")],
            (call, _) =>
            {
                if (call.Id == "a") Assert.True(inbox.TrySubmit("adjust", out receipt));
                return Task.FromResult(new ToolResult("ok"));
            }, message => { rows.Add(message); return Task.CompletedTask; }, _ => { }, cancellationToken: Token,
            commit: row => Task.FromResult(row with { Sequence = rows.Count + 2 }), steering: inbox);
        Assert.Equal("changed", result.Content);
        Assert.Equal(5, (await receipt!)!.Sequence);
        Assert.False(inbox.TrySubmit("after end", out _));
    }

    [Fact]
    public async Task FinalTextCanBeRedirectedButLastWrapUpIsClosed()
    {
        using var inbox = new TurnSteering();
        int calls = 0;
        var model = new Model(messages =>
        {
            if (calls++ == 0)
            {
                Assert.True(inbox.TrySubmit("correction", out _));
                return new("assistant", "first");
            }
            Assert.False(inbox.TrySubmit("outside budget", out _));
            Assert.Contains(messages, row => row.Content == "correction");
            return new("assistant", "final");
        });
        var result = await new AgentLoop(model).RunAsync([new("user", "start")], [], NoCalls,
            _ => Task.CompletedTask, _ => { }, maxIterations: 1, cancellationToken: Token, steering: inbox);
        Assert.Equal("final", result.Content);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task AViewerFailureAfterPersistenceDoesNotRequeueAnInput()
    {
        using var inbox = new TurnSteering();
        Assert.True(inbox.TrySubmit("additional", out var committed));
        Assert.True(inbox.TrySubmit("next", out var next));
        await Assert.ThrowsAsync<IOException>(() => new AgentLoop(new Model(_ => new("assistant", "unused")))
            .RunAsync([new("user", "start")], [], NoCalls, _ => throw new IOException("observer"), _ => { },
                cancellationToken: Token, commit: row => Task.FromResult(row with { Sequence = 2 }), steering: inbox));
        Assert.Equal(2, (await committed)!.Sequence);
        Assert.Null(await next);
    }

    [Fact]
    public async Task CancellationDoesNotCommitPendingCorrection()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var inbox = new TurnSteering();
        Assert.True(inbox.TrySubmit("correction", out var receipt));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new AgentLoop(new Model(_ => new("assistant", "unused"))).RunAsync([new("user", "start")], [],
                NoCalls, _ => throw new InvalidOperationException(), _ => { }, cancellationToken: cancel.Token, steering: inbox));
        Assert.Null(await receipt);
    }
}
