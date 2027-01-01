using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    // Advance only the delay requested by the foreground scheduler, independently of wall time.
    private sealed class LoopClock : TimeProvider
    {
        private DateTimeOffset _time = DateTimeOffset.FromUnixTimeSeconds(1_750_000_000);
        public override DateTimeOffset GetUtcNow() => _time;
        internal void Advance(int seconds) => _time = _time.AddSeconds(seconds);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _time += dueTime;
            return new Timer(callback, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    [Theory]
    [InlineData("Reviewed.\nLOOP_COMPLETE", true)]
    [InlineData("Reviewed.\r\n loop_complete!  \r\n", true)]
    [InlineData("Here is a quote\n> LOOP_COMPLETE", false)]
    [InlineData("Here is a code sample\n~~~sh\nLOOP_COMPLETE", false)]
    [InlineData("Example\nLOOP_COMPLETE\nStill checking", false)]
    [InlineData("LOOP_COMPLETE is an example", false)]
    [InlineData("Example\n~~~\nLOOP_COMPLETE\n~~~", false)]
    [InlineData("Example\n~~~\nhello\n~~~\nLOOP_COMPLETE.", true)]
    public void LoopCompletionRequiresFinalStandaloneMarker(string report, bool expected) =>
        Assert.Equal(expected, AgentHost.StopRequested(report, out _));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoopCadenceStartsFromEachReplyAndNeverReplaysMissedTicks(bool fixedInterval)
    {
        var clock = new LoopClock();
        using var owner = new AgentHost(_profile, _ => _provider, _channels) { LoopTime = clock };
        var id = owner.CreateChat().Id;
        owner.Store.SaveDraft(id, "For later");
        var loop = owner.SaveLoop(id, 0, new(LoopAction.Start, "Inspect the job", fixedInterval ? 30 : null, 3, Later: true));
        List<LoopProgress> steps = [];
        List<DateTimeOffset> starts = [];
        DateTimeOffset now = clock.GetUtcNow();
        _provider.Respond = (messages, _) =>
        {
            starts.Add(clock.GetUtcNow());
            Assert.Contains($"[/loop wakeup #{starts.Count}]", messages[^1].Content);
            Assert.DoesNotContain("For later", messages[^1].Content);
            clock.Advance(1000);
            return Task.FromResult(new ChatMessage("assistant", "The job is still pending."));
        };
        var result = await owner.RunLoopAsync(id, loop.Revision, new(Approve: (request, _) =>
        {
            Assert.Equal("loop_run", request.ToolName);
            Assert.Contains("3 more checks", request.Details);
            Assert.Contains("local", request.Details);
            return Task.FromResult(true);
        }), Token, steps.Add);
        Assert.Equal(LoopStatus.Exhausted, result!.Loop.Status);
        Assert.Equal(3, result.Loop.TicksUsed);
        Assert.Equal(3, starts.Count);
        Assert.Equal(fixedInterval ? 30 : 60, (starts[0] - now).TotalSeconds);
        Assert.Equal(fixedInterval ? 1030 : 1060, (starts[1] - starts[0]).TotalSeconds);
        Assert.Equal(fixedInterval ? 1030 : 1120, (starts[2] - starts[1]).TotalSeconds);
        Assert.Equal(3, steps.Count(s => s.Phase == LoopPhase.Waiting));
        Assert.DoesNotContain(steps, s => s.Phase == LoopPhase.Checking);
        Assert.Equal("For later", owner.Store.Get(id)!.Draft);
        Assert.Equal(result.Answer!.Sequence, result.Loop.LastAnswerSequence);
        Assert.Equal(45, _host.Store.Get(id)!.InputTokens);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.RunLoopAsync(id, result.Loop.Revision, new(Approve: Allow), Token));
    }

    [Theory]
    [InlineData(null, LoopStatus.Done, 1)]
    [InlineData(GoalDone, LoopStatus.Done, 2)]
    [InlineData("{}", LoopStatus.Paused, 2)]
    [InlineData(MoreWork, LoopStatus.Paused, 2)]
    public async Task LoopStopConditionCannotBeBypassedByAMarker(string? verdict, LoopStatus status, int calls)
    {
        var id = _host.CreateChat().Id;
        var loop = _host.SaveLoop(id, 0, new(LoopAction.Start, "Check release status", 30, 2,
            Until: verdict == null ? null : "Both downloads are listed"));
        _provider.Respond = (messages, _) => Task.FromResult(new ChatMessage("assistant",
            CheckingGoal(messages) ? verdict! : GoalReport + "\nLOOP_COMPLETE"));
        var result = await _host.RunLoopAsync(id, loop.Revision, new(Approve: Allow), Token);
        Assert.Equal(status, result!.Loop.Status);
        Assert.Equal(1, result.Loop.TicksUsed);
        Assert.Equal(calls, _provider.Requests.Count);
        if (verdict != null)
        {
            var check = _provider.Requests.Last();
            Assert.Empty(check.Tools);
            Assert.DoesNotContain("LOOP_COMPLETE", check.Messages.Last().Content);
            Assert.False(_routes.Last().AllowRequestRetries);
        }
        Assert.Contains("LOOP_COMPLETE", _host.Store.Messages(id).Last().Content);
        Assert.DoesNotContain(_host.Store.Messages(id), m => m.Content.Contains("verdict"));
    }

    [Fact]
    public async Task LoopCanBeRevokedWhileWaitingAndCannotCompeteWithAGoal()
    {
        var id = _host.CreateChat().Id;
        var loop = _host.SaveLoop(id, 0, new(LoopAction.Start, "Check release status", 300, 2, Later: true));
        var goal = _host.SaveGoal(id, 0, "Review the release", []);
        using var peer = new AgentHost(_profile, _ => _provider, _channels);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var execution = _host.RunLoopAsync(id, loop.Revision, new(Approve: Allow), cancel.Token, step =>
        {
            if (step.Phase == LoopPhase.Waiting) started.TrySetResult();
        });
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            var active = peer.CurrentLoop(id)!;
            Assert.Equal(LoopStatus.Running, active.Status);
            Assert.NotNull(active.NextDueAt);
            Assert.Throws<IOException>(() => peer.ClearLoop(id, active.Revision));
            Assert.Throws<IOException>(() => peer.ArchiveChat(id, true));
            await Assert.ThrowsAsync<IOException>(() =>
                peer.RunGoalAsync(id, goal.Revision, new(Approve: Allow), Token));
            await Assert.ThrowsAsync<IOException>(() =>
                peer.RunLoopAsync(id, active.Revision, new(Approve: Allow), Token));
            var paused = peer.PauseLoop(id, active.Revision);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.WaitAsync(TimeSpan.FromSeconds(5), Token));
            Assert.Equal(paused.Revision, _host.CurrentLoop(id)!.Revision);
            Assert.Equal(0, paused.TicksUsed);
            Assert.Empty(_provider.Requests);
        }
        finally { await cancel.CancelAsync(); }
    }

    [Fact]
    public async Task WaitingLoopYieldsToHumanQueueWithoutCharging()
    {
        var id = _host.CreateChat().Id;
        var loop = _host.SaveLoop(id, 0, new(LoopAction.Start, "Check job", 300, 2, Later: true));
        var result = await _host.RunLoopAsync(id, loop.Revision, new(Approve: Allow), Token, step =>
        {
            if (step.Phase == LoopPhase.Waiting) _host.Store.EnqueueInput(id, "First read this", []);
        });
        Assert.Equal(LoopStatus.Paused, result!.Loop.Status);
        Assert.Equal(0, result.Loop.TicksUsed);
        Assert.Null(result.Answer);
        Assert.Equal("First read this", Assert.Single(_host.Store.QueuedInputs(id)).Text);
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task LoopRetainsInterruptedChargeAndInspectsEffectsOnReviewedResume()
    {
        var id = _host.CreateChat().Id;
        var loop = _host.SaveLoop(id, 0, new(LoopAction.Start, "Check release", 300, 2));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _host.RunLoopAsync(id, loop.Revision, new(Approve: Allow), stop.Token, p =>
            {
                if (p.Phase == LoopPhase.Acting) stop.Cancel();
            }));
        var clock = new LoopClock();
        using var other = new AgentHost(_profile, _ => _provider, _channels) { LoopTime = clock };
        var paused = other.CurrentLoop(id)!;
        Assert.Equal(LoopStatus.Paused, paused.Status);
        Assert.Equal(1, paused.TicksUsed);
        Assert.Empty(_provider.Requests);
        Assert.Null(await other.RunLoopAsync(id, paused.Revision, new(Approve: (_, _) => Task.FromResult(false)), Token));
        Assert.Empty(_provider.Requests);
        var start = clock.GetUtcNow();
        var result = await other.RunLoopAsync(id, paused.Revision, new(Approve: Allow), Token);
        Assert.Equal(LoopStatus.Exhausted, result!.Loop.Status);
        Assert.Equal(2, result.Loop.TicksUsed);
        Assert.Equal(start.AddSeconds(5), result.Loop.LastFiredAt);
        Assert.Contains("Inspect the existing state", Assert.Single(_provider.Requests).Messages.Last().Content);
        other.ClearLoop(id, result.Loop.Revision);
        Assert.Null(_host.CurrentLoop(id));
    }

    [Fact]
    public async Task LoopDeclinePausesAfterOneCheckAndRejectsLateEdits()
    {
        var id = _host.CreateChat(workspace: _workspace).Id;
        var loop = _host.SaveLoop(id, 0, new(LoopAction.Start, "Record a finding", 30, 2, Until: "File saved"));
        RequestTool("write_file", """{"path":"finding.md","content":"test"}""");
        var result = await _host.RunLoopAsync(id, loop.Revision, new(Approve: (request, _) =>
            Task.FromResult(request.ToolName == "loop_run")), Token);
        Assert.Equal(LoopStatus.Paused, result!.Loop.Status);
        Assert.Contains("declined", result.Loop.Reason);
        Assert.Equal(1, result.Loop.TicksUsed);
        Assert.False(File.Exists(Path.Combine(_workspace, "finding.md")));
        Assert.DoesNotContain(_provider.Requests, r => CheckingGoal(r.Messages));
        Assert.Throws<InvalidOperationException>(() => _host.ClearLoop(id, loop.Revision));
    }
}
