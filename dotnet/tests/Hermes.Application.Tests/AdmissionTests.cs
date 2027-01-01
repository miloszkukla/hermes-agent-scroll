using Hermes.Core;
using Hermes.LocalModels;
using Hermes.Routines;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task DispatchPausePreservesDraftQueueAndPrivateHistoryUntilResubmission()
    {
        var chat = _host.CreateChat();
        var id = chat.Id;
        var pending = _host.Store.EnqueueInput(id, "Review me", []);
        _host.Store.SaveDraft(id, "In progress");
        var other = new DispatchPause(new Profile(_profile.Root, "second"));
        other.Engage("Changing the provider", global: true);
        Task<ChatMessage> Resume() => _host.SendAsync(id, pending.Text, cancellationToken: Token,
            expectedSettings: _host.Settings, queued: new(pending.Id, chat.Model, chat.Workspace));
        var error = await Assert.ThrowsAsync<DispatchPausedException>(Resume);
        Assert.DoesNotContain("Changing the provider", error.Message);
        await Assert.ThrowsAsync<DispatchPausedException>(() => _host.SendAsync(id, "new", cancellationToken: Token));
        await Assert.ThrowsAsync<DispatchPausedException>(() => _host.ReplyToPeerAsync([new("user", "new")], Token));
        await Assert.ThrowsAsync<DispatchPausedException>(() => _host.LearnAsync(id, new(Approve: Allow), token: Token));
        await Assert.ThrowsAsync<DispatchPausedException>(() => _host.CompressAsync(id, token: Token));
        Assert.False((await _host.CompressAsync(id, token: Token, previewOnly: true)).Changed);
        Assert.Empty(_host.Store.Messages(id));
        Assert.Equal(pending.Id, Assert.Single(_host.Store.QueuedInputs(id)).Id);
        Assert.Equal("In progress", _host.Store.Get(id)!.Draft);
        Assert.Empty(_provider.Requests);
        Assert.False(_host.Pause.Resume());
        Assert.True(other.Resume(global: true));
        Assert.Equal("Done", (await Resume()).Content);
        Assert.Empty(_host.Store.QueuedInputs(id));
        Assert.Single(_provider.Requests);
    }

    [Fact]
    public async Task DispatchPauseDuringApprovalDoesNotStopAnAdmittedToolRound()
    {
        var chat = _host.CreateChat(workspace: _workspace);
        RequestTool("write_file", """{"path":"approved.md","content":"one"}""");
        var reply = await _host.SendAsync(chat.Id, "One change", new(Approve: (request, _) =>
        {
            Assert.Equal("write_file", request.ToolName);
            new DispatchPause(_profile).Engage();
            return Task.FromResult(true);
        }), cancellationToken: Token);
        Assert.Equal("After tool", reply.Content);
        Assert.Equal("one", File.ReadAllText(Path.Join(_workspace, "approved.md")));
        await Assert.ThrowsAsync<DispatchPausedException>(() =>
            _host.SendAsync(chat.Id, "Again", cancellationToken: Token));
        Assert.Equal(2, _provider.Requests.Count);
        Assert.Single(_host.Store.Messages(chat.Id), row => row.Role == "user");
    }

    [Fact]
    public async Task DispatchPauseBetweenBoardReviewAndAdmissionCreatesNoTaskRun()
    {
        var task = _host.Board.Create("Read the release notes");
        await Assert.ThrowsAsync<DispatchPausedException>(() => _host.RunBoardTaskAsync(task.Id, null, (_, _) =>
        {
            new DispatchPause(_profile).Engage();
            return Task.FromResult(true);
        }, Token));
        Assert.Equal(task.Status, _host.Board.Details(task.Id).Task.Status);
        Assert.Empty(_host.Store.List());
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task DispatchPauseStopsManualRoutinesBeforeTheFirstClaim()
    {
        var routine = _host.Routines.Create(new("Review", "Inspect the files", "every 2h"));
        new DispatchPause(_profile).Engage();
        await Assert.ThrowsAsync<RoutinePausedException>(() => _host.Routines.RunNowAsync(routine.Id, Token));
        Assert.Empty(_host.Routines.History(routine.Id));
        Assert.Equal(routine, _host.Routines.Get(routine.Id));
        Assert.Empty(_host.Store.List());
        Assert.Empty(_provider.Requests);
        Assert.True(_host.Pause.Resume());
        await _host.Routines.RunNowAsync(routine.Id, Token);
        Assert.Single(_provider.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DispatchPauseDuringAGoalFinishesOnlyTheFundedStep(bool duringCheck)
    {
        var id = _host.CreateChat().Id;
        var goal = _host.SaveGoal(id, 0, "Review the release", [], 3);
        _provider.Respond = (messages, _) =>
        {
            bool judging = CheckingGoal(messages);
            if (judging == duringCheck) new DispatchPause(_profile).Engage("operator note");
            return Task.FromResult(new ChatMessage("assistant", judging ? MoreWork : GoalReport));
        };
        var result = await _host.RunGoalAsync(id, goal.Revision, new(Approve: Allow), Token);
        Assert.Equal(GoalStatus.Paused, result!.Goal.Status);
        Assert.Equal(1, result.Goal.TurnsUsed);
        Assert.Contains("New work", result.Goal.Reason);
        Assert.DoesNotContain("operator note", result.Goal.Reason);
        Assert.Equal(GoalReport, result.Answer!.Content);
        Assert.Equal(2, _provider.Requests.Count);
        await Assert.ThrowsAsync<DispatchPausedException>(() => _host.RunGoalAsync(id, result.Goal.Revision,
            new(Approve: (_, _) => throw new InvalidOperationException("Stale approval request")), Token));
        Assert.True(_host.Pause.Resume());
        Assert.Equal(result.Goal, _host.CurrentGoal(id));
        Assert.Equal(2, _provider.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DispatchPauseAfterAutomationReviewDoesNotChargeOrChangeTheRun(bool recurring)
    {
        var id = _host.CreateChat().Id;
        var callbacks = new TurnCallbacks(Approve: (_, _) =>
        {
            new DispatchPause(_profile).Engage();
            return Task.FromResult(true);
        });
        if (recurring)
        {
            var loop = _host.SaveLoop(id, 0, new(LoopAction.Start, "Check job", 300, 2));
            await Assert.ThrowsAsync<DispatchPausedException>(() => _host.RunLoopAsync(id, loop.Revision, callbacks, Token));
            Assert.Equal(loop, _host.CurrentLoop(id));
        }
        else
        {
            var goal = _host.SaveGoal(id, 0, "Check job", [], 2);
            await Assert.ThrowsAsync<DispatchPausedException>(() => _host.RunGoalAsync(id, goal.Revision, callbacks, Token));
            Assert.Equal(goal.Revision, _host.CurrentGoal(id)!.Revision);
            Assert.Equal(0, _host.CurrentGoal(id)!.TotalTurns);
        }
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task DispatchPauseDuringAWaitHoldsTheLoopWithoutCharging()
    {
        var id = _host.CreateChat().Id;
        var loop = _host.SaveLoop(id, 0, new(LoopAction.Start, "Check job", 300, 2, Later: true));
        var result = await _host.RunLoopAsync(id, loop.Revision, new(Approve: Allow), Token, step =>
        {
            if (step.Phase == LoopPhase.Waiting) new DispatchPause(_profile).Engage();
        });
        Assert.Equal(LoopStatus.Paused, result!.Loop.Status);
        Assert.Equal(0, result.Loop.TicksUsed);
        Assert.Null(result.Answer);
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task DispatchPauseBlocksLocalLaunchAfterApprovalAndLeavesAnExistingServerAvailable()
    {
        if (!LocalServerSupport.IsSupported) return;
        var (model, engine) = LocalInputs();
        await Assert.ThrowsAsync<DispatchPausedException>(() => _host.StartLocalModelAsync(model, engine, (_, _) =>
        {
            new DispatchPause(_profile).Engage();
            return Task.FromResult(true);
        }, token: Token));
        Assert.Empty(_host.Store.List());
        Assert.True(_host.Pause.Resume());
        await using var local = await _host.StartLocalModelAsync(model, engine, Allow, token: Token);
        Assert.NotNull(local);
        new DispatchPause(_profile).Engage();
        await Assert.ThrowsAsync<DispatchPausedException>(() => local.SendAsync("held", token: Token));
        Assert.Empty(_host.Store.Messages(local.SessionId));
        Assert.True(_host.Pause.Resume());
        Assert.False((await local.SendAsync("only this", token: Token)).IsError);
        Assert.Single(_host.Store.Messages(local.SessionId), row => row.Role == "user");
    }
}
