using System.Text.Json;

namespace Hermes.Codex.Tests;

public sealed partial class CodexThreadTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationUsesOnlyAnAcknowledgedTurnAndAbandonsAStalledInterrupt(bool accepted)
    {
        var stalled = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = new TaskCompletionSource<CodexNotice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new Wire
        {
            OnRead = _ => { waiting.TrySetResult(); return reading.Task; },
            OnInterrupt = _ => stalled.Task
        };
        if (accepted)
            wire.OnTurn = w => { w.Delta("answer", Hidden); w.Item(Answer(Hidden)); };
        else
            wire.OnSubmit = _ =>
            {
                wire.Push("turn/started", new { threadId = ThreadId, turn = wire.Running() });
                waiting.TrySetResult();
                return stalled.Task;
            };
        var thread = await CodexThread.StartAsync(wire, Model, Token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var shown = new List<string>();
        var sending = thread.SendAsync(Question, shown.Add, stop.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => thread.SendAsync("concurrent", shown.Add, Token));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(TimeSpan.FromSeconds(4), Token));
        Assert.Equal(accepted ? 3 : 2, wire.Calls.Count);
        if (accepted)
        {
            var interrupt = wire.Calls[^1];
            Assert.Equal("turn/interrupt", interrupt.Method);
            Assert.True(JsonElement.DeepEquals(Json(new { threadId = ThreadId, turnId = TurnId }), interrupt.Parameters));
        }
        // Post-cancellation results cannot reactivate the retired owner or project buffered answers.
        reading.TrySetResult(new("turn/completed", Json(new
        {
            threadId = ThreadId, turn = new { id = TurnId, status = "completed", items = Array.Empty<object>() }
        })));
        stalled.TrySetResult(Json(new { turn = wire.Running() }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => thread.SendAsync("again", shown.Add, Token));
        Assert.Empty(shown);
    }

    [Fact]
    public async Task APreCancelledStartOrSendHasNoWireSideEffects()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancelled.Cancel();
        var wire = new Wire();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CodexThread.StartAsync(wire, Model, cancelled.Token));
        Assert.Empty(wire.Calls);
        var thread = await CodexThread.StartAsync(wire, Model, Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => thread.SendAsync(Question, _ => { }, cancelled.Token));
        Assert.Single(wire.Calls);
    }

    [Fact]
    public async Task SameTurnIdCannotAcceptASecondQuestionOrRevealAStaleAnswer()
    {
        var wire = new Wire { OnTurn = w => w.Success() };
        var thread = await CodexThread.StartAsync(wire, Model, Token);
        var shown = new List<string>();
        await thread.SendAsync(Question, shown.Add, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => thread.SendAsync("different", shown.Add, Token));
        Assert.Equal("Reply", Assert.Single(shown));
        Assert.Equal(3, wire.Calls.Count);
    }

    [Theory]
    [InlineData("completion")]
    [InlineData("account")]
    [InlineData("wrong-thread")]
    [InlineData("remote")]
    [InlineData("too-many")]
    public async Task QueuedUnexpectedEventsPreventTheNextTextFromLeavingTheClient(string reason)
    {
        var wire = new Wire { OnTurn = w => w.Success() };
        var thread = await CodexThread.StartAsync(wire, Model, Token);
        var shown = new List<string>();
        await thread.SendAsync(Question, shown.Add, Token);
        switch (reason)
        {
            case "completion": wire.Done(); break;
            case "account": wire.Push("account/updated", new { authMode = "apiKey" }); break;
            case "wrong-thread": wire.Push("thread/status/changed", new { threadId = "other", status = new { type = "idle" } }); break;
            case "remote": wire.Push("remoteControl/status/changed", new { status = "connected" }); break;
            case "too-many":
                for (int i = 0; i < 129; i++) wire.Push("account/rateLimits/updated", new { rateLimits = new { } });
                break;
        }
        wire.Current = "turn-2";
        await Assert.ThrowsAsync<InvalidOperationException>(() => thread.SendAsync("private", shown.Add, Token));
        Assert.Equal("Reply", Assert.Single(shown));
        Assert.Equal(2, wire.Calls.Count);
    }

    [Fact]
    public async Task IncompatibleThreadStartedNoticeOrStaleTurnPreventsStartup()
    {
        var wire = new Wire();
        wire.Done();
        await Assert.ThrowsAsync<InvalidOperationException>(() => CodexThread.StartAsync(wire, Model, Token));
        Assert.Empty(wire.Calls);
        wire.OnThread = w =>
        {
            var thread = w.Confirmation["thread"]!.DeepClone();
            thread["environments"] = null;
            w.Push("thread/started", new { thread });
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => CodexThread.StartAsync(wire, Model, Token));
        Assert.Single(wire.Calls);
    }

    [Fact]
    public async Task SecretDiagnosticsAndInnerExceptionsDoNotEscapeFromWireOrCallbacks()
    {
        var wire = new Wire { OnThread = _ => throw new IOException(Hidden) };
        var opening = await Assert.ThrowsAsync<InvalidOperationException>(() => CodexThread.StartAsync(wire, Model, Token));
        Assert.DoesNotContain(Hidden, opening.ToString());
        wire = new Wire { OnSubmit = _ => throw new IOException(Hidden) };
        var thread = await CodexThread.StartAsync(wire, Model, Token);
        var send = await Assert.ThrowsAsync<InvalidOperationException>(() => thread.SendAsync(Question, _ => { }, Token));
        Assert.DoesNotContain(Hidden, send.ToString());
        wire = new Wire { OnTurn = w => w.Success() };
        thread = await CodexThread.StartAsync(wire, Model, Token);
        var display = await Assert.ThrowsAsync<InvalidOperationException>(() => thread.SendAsync(Question, _ => throw new IOException(Hidden), Token));
        Assert.DoesNotContain(Hidden, display.ToString());
    }

    [Fact]
    public async Task BoundedUtf8AndTextValidationApplyBeforeDispatchAndBeforeShowingOutput()
    {
        var wire = new Wire { OnTurn = w => w.Success() };
        var thread = await CodexThread.StartAsync(wire, Model, Token);
        foreach (var invalid in new[] { " \t", "abc\0def", "\u001b[0m", "\ud800", new string('é', 65537) })
            await Assert.ThrowsAsync<ArgumentException>(() => thread.SendAsync(invalid, _ => { }, Token));
        Assert.Single(wire.Calls);
        var valid = await thread.SendAsync(new string('é', 65536), _ => { }, Token);
        Assert.Equal("Reply", valid.Text);
        foreach (var invalid in new[] { "", "\u001b[2J", "x\0y", new string('é', 262145) })
            await RejectTurn(w => { w.Item(Answer(invalid)); w.Done(); }, false);
    }
}
