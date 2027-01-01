using System.Diagnostics;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private const string GoalReport = "The manifest now lists both archives under downloads.";
    private const string MoreWork = """{"verdict":"continue","reason":"Verify the second entry."}""";
    private const string GoalDone = """
        {"verdict":"done","reason":"Both entries were reported.","evidence":["The manifest now lists both archives under downloads."]}
        """;

    private static bool CheckingGoal(IReadOnlyList<ChatMessage> messages) =>
        messages[0].Content.StartsWith("Evaluate the user's standing goal", StringComparison.Ordinal);

    [Fact]
    public async Task GoalChargesEachApprovedTurnAndItsIsolatedCheckWithoutOverwritingDraft()
    {
        var id = _host.CreateChat(workspace: _workspace, model: "selected").Id;
        _host.Store.SaveDraft(id, "a different idea");
        _host.Store.Append(id, new ChatMessage("user", "unrelated private conversation"));
        var goal = _host.SaveGoal(id, 0, "Fix the manifest", ["Check both archives"], 3);
        List<GoalProgress> progress = [];
        List<ApprovalRequest> requests = [];
        List<TokenUsage> costs = [];
        int turns = 0;
        _provider.Respond = (messages, _) => Task.FromResult(new ChatMessage("assistant",
            CheckingGoal(messages) ? (turns == 1 ? MoreWork : GoalDone) :
            ++turns == 1 ? "The first archive is listed in the manifest." : GoalReport));
        var result = await _host.RunGoalAsync(id, goal.Revision, new(Approve: (request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(true);
        }, Usage: costs.Add), Token, progress.Add);

        var review = Assert.Single(requests);
        Assert.Equal("goal_run", review.ToolName);
        Assert.Contains("Check both archives", review.Details);
        Assert.Contains("3 agent turns", review.Details);
        Assert.Contains("selected", review.Details);
        Assert.Contains(_workspace, review.Details);
        Assert.NotNull(result);
        Assert.Equal(GoalStatus.Done, result.Goal.Status);
        Assert.Equal(2, result.Goal.TotalTurns);
        Assert.Equal(2, result.Goal.TurnsUsed);
        Assert.Equal(result.Answer!.Sequence, result.Goal.LastAnswerSequence);
        Assert.Equal(GoalReport, result.Answer.Content);
        Assert.Equal([GoalPhase.Acting, GoalPhase.Checking, GoalPhase.Acting, GoalPhase.Checking, GoalPhase.Settled],
            progress.Select(step => step.Phase));
        Assert.Equal([1, 1, 2, 2, 2], progress.Select(step => step.Goal.TurnsUsed));
        var chat = _host.Store.Get(id)!;
        Assert.Equal("a different idea", chat.Draft);
        Assert.Equal(60, chat.InputTokens);
        Assert.Equal(20, chat.OutputTokens);
        Assert.Equal(4, costs.Count);
        Assert.All(_routes, route => Assert.Equal("selected", route.Model));
        Assert.Equal([true, false, true, false], _routes.Select(route => route.AllowRequestRetries));
        var checks = _provider.Requests.Where(r => CheckingGoal(r.Messages)).ToArray();
        Assert.Equal(2, checks.Length);
        Assert.All(checks, check =>
        {
            Assert.Empty(check.Tools);
            Assert.Equal(2, check.Messages.Count);
            Assert.DoesNotContain("unrelated private conversation", check.Messages[1].Content);
        });
        var history = _host.Store.Messages(id);
        Assert.DoesNotContain(history, m => m.Content.Contains("verdict") || m.Content.Contains("Verify the second entry."));
        Assert.Contains(history, m => m.Role == "user" && m.Content.Contains("Continuing toward"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.RunGoalAsync(id, result.Goal.Revision, new(Approve: Allow), Token));
    }

    [Fact]
    public async Task GoalDeclineOrAbsentApprovalCannotDispatchOrCharge()
    {
        var id = _host.CreateChat().Id;
        var goal = _host.SaveGoal(id, 0, "Write release notes", []);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.RunGoalAsync(id, goal.Revision, new(), Token));
        var denied = await _host.RunGoalAsync(id, goal.Revision, new(Approve: (_, _) => Task.FromResult(false)), Token);
        Assert.Null(denied);
        Assert.Equal(goal.Revision, _host.CurrentGoal(id)!.Revision);
        Assert.Empty(_provider.Requests);
        Assert.Empty(_host.Store.Messages(id));
    }

    [Fact]
    public void GoalDoesNotPersistKnownOrRecognizableCredentials()
    {
        var id = _host.CreateChat().Id;
        _host.ConfigureTemporary(_host.Settings, "opaque-local-credential");
        Assert.Throws<ArgumentException>(() => _host.SaveGoal(id, 0, "Use opaque-local-credential", []));
        Assert.Throws<ArgumentException>(() => _host.SaveGoal(id, 0, "Create a file", ["Bearer example-token"]));
        Assert.Null(_host.CurrentGoal(id));
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("session")]
    [InlineData("goal")]
    [InlineData("key")]
    [InlineData("queue")]
    public async Task GoalRevalidatesAfterOperatorApproval(string change)
    {
        var id = _host.CreateChat().Id;
        var goal = _host.SaveGoal(id, 0, "Review notes", []);
        using var other = new AgentHost(_profile, _ => _provider, _channels);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.RunGoalAsync(id, goal.Revision, new(Approve: (_, _) =>
        {
            switch (change)
            {
                case "profile": other.Configure(other.Settings with { Access = AccessMode.Chat }); break;
                case "session": other.Store.Append(id, new ChatMessage("user", "Other request")); break;
                case "goal": other.Store.EditGoal(id, goal.Revision, "Different goal"); break;
                case "key": _host.ConfigureTemporary(_host.Settings, "new-key"); break;
                case "queue": other.Store.EnqueueInput(id, "Queued turn", []); break;
            }
            return Task.FromResult(true);
        }), Token));
        Assert.Empty(_provider.Requests);
        Assert.Equal(0, _host.CurrentGoal(id)!.TotalTurns);
    }

    [Fact]
    public async Task GoalRequiresActivePrivateChatAndExplicitProviderBinding()
    {
        var api = _host.Store.Create(apiManaged: true);
        Assert.Throws<InvalidOperationException>(() => _host.SaveGoal(api.Id, 0, "Investigate", []));
        var id = _host.Store.Create().Id;
        _host.Store.Append(id, new ChatMessage("user", "Imported message"));
        var goal = _host.SaveGoal(id, 0, "Review this import", []);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.RunGoalAsync(id, goal.Revision, new(Approve: Allow), Token));
        _host.ArchiveChat(id, true);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.RunGoalAsync(id, goal.Revision, new(Approve: Allow), Token));
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task GoalKeepsSessionLeaseThroughCheckAndHonorsPauseFromSecondOwner()
    {
        var id = _host.CreateChat().Id;
        var goal = _host.SaveGoal(id, 0, "Check pending tasks", []);
        using var other = new AgentHost(_profile, _ => _provider, _channels);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var judging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _provider.Respond = async (messages, ct) =>
        {
            if (!CheckingGoal(messages)) return new ChatMessage("assistant", GoalReport);
            judging.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new UnreachableException();
        };
        var running = _host.RunGoalAsync(id, goal.Revision, new(Approve: Allow), stop.Token);
        try
        {
            await judging.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            var active = other.CurrentGoal(id)!;
            Assert.Equal(GoalStatus.Running, active.Status);
            Assert.Equal(1, active.TotalTurns);
            Assert.NotNull(active.LastAnswerSequence);
            Assert.Throws<IOException>(() => other.ArchiveChat(id, true));
            Assert.Throws<IOException>(() => other.ClearGoal(id, active.Revision));
            Assert.Throws<IOException>(() => other.ChooseChatModel(other.ReviewProvider(id), "different"));
            Assert.Throws<InvalidOperationException>(() => _host.Configure(_host.Settings with { Model = "other" }));
            await Assert.ThrowsAsync<IOException>(() => other.SendAsync(id, "one more", cancellationToken: Token));
            await Assert.ThrowsAsync<IOException>(() => other.RunGoalAsync(id, active.Revision, new(Approve: Allow), Token));
            Assert.Throws<InvalidOperationException>(() => other.PauseGoal(id, goal.Revision));
            var paused = other.PauseGoal(id, active.Revision);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10), Token));
            Assert.Equal(paused.Revision, _host.CurrentGoal(id)!.Revision);
            Assert.Equal(GoalStatus.Paused, _host.CurrentGoal(id)!.Status);
            Assert.Equal(2, _provider.Requests.Count);
            Assert.False(_host.ChatInUse(id));
        }
        finally { await stop.CancelAsync(); }
    }

    [Fact]
    public async Task GoalToolRefusalEndsAutomaticWorkWithoutJudgment()
    {
        var id = _host.CreateChat(workspace: _workspace).Id;
        var goal = _host.SaveGoal(id, 0, "Save the configuration", []);
        RequestTool("write_file", """{"path":"private.md","content":"test"}""");
        List<string> requests = [];
        var result = await _host.RunGoalAsync(id, goal.Revision, new(Approve: (request, _) =>
        {
            requests.Add(request.ToolName);
            return Task.FromResult(request.ToolName == "goal_run");
        }), Token);
        Assert.Equal(["goal_run", "write_file"], requests);
        Assert.False(File.Exists(Path.Combine(_workspace, "private.md")));
        Assert.Equal(GoalStatus.Paused, result!.Goal.Status);
        Assert.Contains("declined", result.Goal.Reason);
        Assert.Equal(1, result.Goal.TotalTurns);
        Assert.DoesNotContain(_provider.Requests, r => CheckingGoal(r.Messages));
    }

    [Theory]
    [InlineData("acting")]
    [InlineData("checking")]
    [InlineData("before")]
    public async Task GoalNeverConsumesHeldInput(string when)
    {
        var id = _host.CreateChat().Id;
        var goal = _host.SaveGoal(id, 0, "Check current progress", []);
        _provider.Respond = (messages, _) =>
        {
            var judging = CheckingGoal(messages);
            if (when == (judging ? "checking" : "acting")) _host.Store.EnqueueInput(id, "held", []);
            return Task.FromResult(new ChatMessage("assistant", judging ? MoreWork : GoalReport));
        };
        if (when == "before")
        {
            _host.Store.EnqueueInput(id, "held", []);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _host.RunGoalAsync(id, goal.Revision, new(Approve: Allow), Token));
            Assert.Empty(_provider.Requests);
        }
        else
        {
            var result = await _host.RunGoalAsync(id, goal.Revision, new(Approve: Allow), Token);
            Assert.Equal(GoalStatus.Paused, result!.Goal.Status);
            Assert.Contains("queued input", result.Goal.Reason);
            Assert.Equal(1, result.Goal.TotalTurns);
            Assert.Equal(when == "checking" ? 2 : 1, _provider.Requests.Count);
        }
        Assert.Equal("held", Assert.Single(_host.Store.QueuedInputs(id)).Text);
    }

    [Theory]
    [InlineData("{}", "error")]
    [InlineData("not json", "error")]
    [InlineData("""{"verdict":"wait","reason":"Indexing","wait_for_seconds":7}""", "wait")]
    [InlineData("""{"verdict":"blocked","reason":"No remote access."}""", "blocked")]
    [InlineData("""{"verdict":"needs_user","reason":"Confirm scope."}""", "needs_user")]
    [InlineData("""{"verdict":"needs_external","reason":"Wait for reviewer."}""", "needs_external")]
    [InlineData("""{"verdict":"done","reason":"Complete","evidence":["fabricated report"]}""", "error")]
    public async Task GoalPausesOnNonContinuationOrUnreliableJudgment(string response, string verdict)
    {
        var id = _host.CreateChat().Id;
        var goal = _host.SaveGoal(id, 0, "Check result", []);
        _provider.Respond = (messages, _) =>
            Task.FromResult(new ChatMessage("assistant", CheckingGoal(messages) ? response : GoalReport));
        var result = await _host.RunGoalAsync(id, goal.Revision, new(Approve: Allow), Token);
        Assert.Equal(GoalStatus.Paused, result!.Goal.Status);
        Assert.Equal(verdict, result.Goal.Verdict);
        Assert.Equal(verdict == "wait" ? 7 : null, result.Goal.WaitSeconds);
        Assert.Equal(2, _provider.Requests.Count);
    }

    [Fact]
    public async Task GoalBudgetStopsAndResumeReviewsPriorWorkWithNewAuthorization()
    {
        var id = _host.CreateChat().Id;
        var goal = _host.SaveGoal(id, 0, "Check result", [], 1);
        _provider.Respond = (messages, _) =>
            Task.FromResult(new ChatMessage("assistant", CheckingGoal(messages) ? MoreWork : GoalReport));
        var result = await _host.RunGoalAsync(id, goal.Revision, new(Approve: Allow), Token);
        Assert.Equal(GoalStatus.Paused, result!.Goal.Status);
        Assert.Contains("exhausted", result.Goal.Reason);
        Assert.Equal(1, result.Goal.TotalTurns);
        using var other = new AgentHost(_profile, _ => _provider, _channels);
        var second = await other.RunGoalAsync(id, result.Goal.Revision, new(Approve: (request, _) =>
        {
            Assert.Contains("Previously charged turns   1", request.Details);
            return Task.FromResult(true);
        }), Token);
        Assert.Equal(2, second!.Goal.TotalTurns);
        Assert.Equal(1, second.Goal.TurnsUsed);
        Assert.Contains("Inspect the existing state", _provider.Requests.ElementAt(2).Messages.Last().Content);
        other.ClearGoal(id, second.Goal.Revision);
        Assert.Null(_host.CurrentGoal(id));
        Assert.Equal(4, _provider.Requests.Count);
    }

    [Fact]
    public async Task GoalCancellationRetainsChargeAndNoAutomaticReplay()
    {
        var id = _host.CreateChat().Id;
        var goal = _host.SaveGoal(id, 0, "Check files", []);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _host.RunGoalAsync(id, goal.Revision, new(Approve: Allow), stop.Token, p =>
            {
                if (p.Phase == GoalPhase.Acting) stop.Cancel();
            }));
        using var other = new AgentHost(_profile, _ => _provider, _channels);
        var paused = other.CurrentGoal(id)!;
        Assert.Equal(GoalStatus.Paused, paused.Status);
        Assert.Equal(1, paused.TotalTurns);
        Assert.Null(paused.LastAnswerSequence);
        Assert.Empty(_provider.Requests);
        Assert.Empty(other.Store.Messages(id));
    }
}
