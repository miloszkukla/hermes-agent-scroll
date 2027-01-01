using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class GoalTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesGoal-");
    private readonly SessionStore _store;
    private readonly string _id;
    private string Database => Path.Combine(_root.FullName, "conversations.db");

    public GoalTests()
    {
        _store = new SessionStore(Database, "work");
        _id = _store.Create("Task").Id;
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }

    private GoalRun Start(int budget = 3)
    {
        var goal = _store.SetGoal(_id, "Verify both tasks", budget, ["First", "Second"]);
        return _store.BeginGoalRun(_id, goal.Revision);
    }

    private GoalRun Answer(GoalRun run)
    {
        var charged = _store.ChargeGoalTurn(run);
        var rows = _store.AppendBatch(_id, [new("user", "Work on it"), new("assistant", "Report")]);
        return _store.RecordGoalAnswer(charged, rows[^1].Sequence);
    }

    [Fact]
    public void OlderNativeDatabasesGainGoalSupportWithoutChangingExistingChats()
    {
        var saved = _store.Append(_id, new("user", "Before the update"));
        _store.SaveDraft(_id, "Not sent");
        _store.Dispose();
        using (var db = new SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "DROP TABLE session_goals";
            command.ExecuteNonQuery();
        }
        using var upgraded = new SessionStore(Database, "work");
        Assert.Null(upgraded.GetGoal(_id));
        var goal = upgraded.SetGoal(_id, "Review", 5);
        Assert.Equal(goal.Revision, upgraded.GetGoal(_id)!.Revision);
        Assert.Equal(saved, Assert.Single(upgraded.Messages(_id)));
        Assert.Equal("Not sent", upgraded.Get(_id)!.Draft);
    }

    [Fact]
    public void ANewGoalStartsPausedWithAnImmutableChecklistAndNoNewMessageOrDraftChanges()
    {
        _store.SaveDraft(_id, "Private draft");
        var before = _store.Get(_id);
        string[] criteria = [" Confirm tests ", "Confirm examples"];
        var goal = _store.SetGoal(_id, " Review work ", 4, criteria);
        criteria[0] = "Changed by caller";
        Assert.Equal("Review work", goal.Objective);
        Assert.Equal(["Confirm tests", "Confirm examples"], goal.Criteria);
        Assert.Equal(GoalStatus.Paused, goal.Status);
        Assert.True(goal.Revision > 0);
        Assert.Equal(0, goal.TurnsUsed);
        Assert.Equal(0L, goal.TotalTurns);
        Assert.Equal(4, goal.MaxTurns);
        Assert.Null(goal.LastAnswerSequence);
        Assert.Equal(_id, goal.SessionId);
        Assert.Equal(before, _store.Get(_id));
        Assert.Equal(goal.Criteria, _store.GetGoal(_id)!.Criteria);
        Assert.Empty(_store.Search("Review work"));
        Assert.Empty(_store.Messages(_id));
        Assert.Empty(_store.QueuedInputs(_id));
    }

    [Fact]
    public void ClearingAndRecreatingNeverReusesARevisionOrAcceptsStaleEdits()
    {
        using var other = new SessionStore(Database, "work");
        var original = _store.SetGoal(_id, "Same text", 5);
        Assert.Throws<InvalidOperationException>(() => other.SetGoal(_id, "No revision", 3));
        _store.ClearGoal(_id, original.Revision);
        Assert.Null(other.GetGoal(_id));
        var recreated = other.SetGoal(_id, original.Objective, original.MaxTurns);
        Assert.True(recreated.Revision > original.Revision);
        Assert.Throws<InvalidOperationException>(() => _store.EditGoal(_id, original.Revision, "Stale edit"));
        Assert.Throws<InvalidOperationException>(() => _store.PauseGoal(_id, original.Revision));
        Assert.Throws<InvalidOperationException>(() => _store.ClearGoal(_id, original.Revision));
        Assert.Throws<InvalidOperationException>(() => _store.BeginGoalRun(_id, original.Revision));
        var replaced = _store.SetGoal(_id, "Different goal", 8, expectedRevision: recreated.Revision);
        Assert.True(replaced.Revision > recreated.Revision);
        Assert.Equal("Different goal", other.GetGoal(_id)!.Objective);
    }

    [Fact]
    public void ApprovedBudgetIsChargedOncePerStepAndCanBeRenewedWithoutLosingTotalEffort()
    {
        var run = Start(2);
        Assert.Null(run.StepId);
        var first = Answer(run);
        Assert.Equal(1, first.Goal.TurnsUsed);
        Assert.Equal(1L, first.Goal.TotalTurns);
        var next = _store.FinishGoalTurn(first, "continue", "One remains");
        Assert.Equal(GoalStatus.Running, next.Goal.Status);
        Assert.Null(next.StepId);
        Assert.Equal(first.RunId, next.RunId);
        var second = Answer(next);
        Assert.NotEqual(first.StepId, second.StepId);
        Assert.True(second.Goal.LastAnswerSequence > first.Goal.LastAnswerSequence);
        var spent = _store.FinishGoalTurn(second, "continue", "Further work");
        Assert.Equal(GoalStatus.Paused, spent.Goal.Status);
        Assert.Contains("budget", spent.Goal.Reason);
        Assert.Equal(2, spent.Goal.TurnsUsed);
        Assert.Equal(2L, spent.Goal.TotalTurns);
        Assert.Throws<InvalidOperationException>(() => _store.ChargeGoalTurn(spent));
        var fresh = _store.BeginGoalRun(_id, spent.Goal.Revision);
        Assert.NotEqual(run.RunId, fresh.RunId);
        Assert.Equal(0, fresh.Goal.TurnsUsed);
        Assert.Equal(2, fresh.Goal.MaxTurns);
        Assert.Equal(2L, fresh.Goal.TotalTurns);
        var done = _store.FinishGoalTurn(Answer(fresh), "done", "Verified");
        Assert.Equal(GoalStatus.Done, done.Goal.Status);
        Assert.Equal(3L, done.Goal.TotalTurns);
        Assert.Equal(1, done.Goal.TurnsUsed);
        Assert.Throws<InvalidOperationException>(() => _store.BeginGoalRun(_id, done.Goal.Revision));
    }

    [Fact]
    public void RestartPreservesAnInterruptedChargeAndRequiresTheOperatorToRevokeItsOwner()
    {
        var first = Answer(Start());
        var next = _store.FinishGoalTurn(first, "continue", "Keep going");
        var interrupted = _store.ChargeGoalTurn(next);
        _store.Dispose();
        using var reopened = new SessionStore(Database, "work");
        var saved = Assert.IsType<SessionGoal>(reopened.GetGoal(_id));
        Assert.Equal(GoalStatus.Running, saved.Status);
        Assert.Equal(2, saved.TurnsUsed);
        Assert.Equal(2L, saved.TotalTurns);
        Assert.Equal(first.Goal.LastAnswerSequence, saved.LastAnswerSequence);
        string publicState = JsonSerializer.Serialize(saved);
        Assert.DoesNotContain(interrupted.RunId, publicState);
        Assert.DoesNotContain(interrupted.StepId!, publicState);
        Assert.Throws<InvalidOperationException>(() => reopened.BeginGoalRun(_id, saved.Revision, 10));
        Assert.Throws<InvalidOperationException>(() => reopened.EditGoal(_id, saved.Revision, "New"));
        Assert.Throws<InvalidOperationException>(() => reopened.SetGoal(_id, "New", 4, expectedRevision: saved.Revision));
        Assert.Throws<InvalidOperationException>(() => reopened.ClearGoal(_id, saved.Revision));
        var paused = reopened.PauseGoal(_id, saved.Revision, "Recovered");
        Assert.Equal(GoalStatus.Paused, paused.Status);
        Assert.Equal("Recovered", paused.Reason);
        var resumed = reopened.BeginGoalRun(_id, paused.Revision, 1);
        Assert.Equal(0, resumed.Goal.TurnsUsed);
        Assert.Equal(2L, resumed.Goal.TotalTurns);
        Assert.NotEqual(interrupted.RunId, resumed.RunId);
        Assert.Throws<InvalidOperationException>(() => reopened.StopGoalRun(interrupted, "Late cancellation"));
        Assert.Equal(2, reopened.Messages(_id).Count);
    }

    [Fact]
    public void EditingPreservesProgressAndOnlyAnExplicitBudgetChangeResetsTheRound()
    {
        var first = _store.FinishGoalTurn(Answer(Start(5)), "continue", "Next");
        var answered = Answer(first);
        var paused = _store.StopGoalRun(answered, "Review");
        var changed = _store.EditGoal(_id, paused.Revision, "New words", ["Check output"], 5);
        Assert.Equal(2, changed.TurnsUsed);
        Assert.Equal(["Check output"], changed.Criteria);
        var reduced = _store.EditGoal(_id, changed.Revision, "New words", maxTurns: 1);
        Assert.Equal(1, reduced.MaxTurns);
        Assert.Equal(0, reduced.TurnsUsed);
        Assert.Equal(2L, reduced.TotalTurns);
        Assert.Equal(paused.LastAnswerSequence, reduced.LastAnswerSequence);
        Assert.Equal(paused.CreatedAt, reduced.CreatedAt);
        Assert.Equal(changed.Criteria, reduced.Criteria);
        var complete = _store.FinishGoalTurn(Answer(_store.BeginGoalRun(_id, reduced.Revision)), "done", "Complete");
        Assert.Equal(GoalStatus.Done, complete.Goal.Status);
        Assert.Equal(3L, complete.Goal.TotalTurns);
        var edited = _store.EditGoal(_id, complete.Goal.Revision, "One more", []);
        Assert.Equal(GoalStatus.Paused, edited.Status);
        Assert.Empty(edited.Criteria);
        Assert.Null(edited.Verdict);
    }

    [Fact]
    public void StaleOwnersAndStepsCannotAlterALaterRunEvenWithItsLatestPublicRevision()
    {
        using var observer = new SessionStore(Database, "work");
        var original = Start();
        var answered = Answer(original);
        var paused = observer.PauseGoal(_id, answered.Goal.Revision);
        Assert.Throws<InvalidOperationException>(() => _store.FinishGoalTurn(answered, "done", "Late"));
        var resumed = _store.BeginGoalRun(_id, paused.Revision);
        Assert.Equal(1, resumed.Goal.TurnsUsed);
        var current = Answer(resumed);
        var staleOwner = answered with { Goal = current.Goal, StepId = current.StepId };
        var staleStep = current with { StepId = answered.StepId };
        foreach (var stale in new[] { staleOwner, staleStep, answered, original })
        {
            Assert.Throws<InvalidOperationException>(() => _store.StopGoalRun(stale, "Not yours"));
            Assert.Throws<InvalidOperationException>(() => _store.FinishGoalTurn(stale, "done", "Late"));
            Assert.Throws<InvalidOperationException>(() => _store.ChargeGoalTurn(stale));
        }
        Assert.Equal(current.Goal.Revision, observer.GetGoal(_id)!.Revision);
        Assert.Equal(GoalStatus.Done, _store.FinishGoalTurn(current, "done", "Verified").Goal.Status);
    }

    [Fact]
    public async Task SimultaneousClientsCanOnlyChargeOneTurnForTheSameLease()
    {
        using var peer = new SessionStore(Database, "work");
        var run = Start();
        var tasks = new[] { _store, peer }.Select(store => Task.Run(() =>
        {
            try { return store.ChargeGoalTurn(run); }
            catch (InvalidOperationException) { return null; }
        }, TestContext.Current.CancellationToken));
        var results = await Task.WhenAll(tasks);
        var step = Assert.Single(results.OfType<GoalRun>());
        Assert.Equal(1L, peer.GetGoal(_id)!.TotalTurns);
        Assert.NotNull(step.StepId);
        Assert.Throws<InvalidOperationException>(() => peer.ChargeGoalTurn(step));
        Assert.Throws<InvalidOperationException>(() => peer.FinishGoalTurn(step, "done", "No answer"));
    }

    [Fact]
    public void ACommittedFinalAssistantAfterTheChargeMustStillBeTheLatestWhenJudged()
    {
        var previous = _store.Append(_id, new("assistant", "Older"));
        var step = _store.ChargeGoalTurn(Start());
        Assert.Throws<InvalidOperationException>(() => _store.RecordGoalAnswer(step, previous.Sequence));
        var foreign = _store.Append(_store.Create("Other").Id, new("assistant", "Other"));
        Assert.Throws<InvalidOperationException>(() => _store.RecordGoalAnswer(step, foreign.Sequence));
        var question = _store.Append(_id, new("user", "Work"));
        Assert.Throws<InvalidOperationException>(() => _store.RecordGoalAnswer(step, question.Sequence));
        var call = _store.Append(_id, new("assistant", "", [new("a", "inspect", "{}")]));
        Assert.Throws<InvalidOperationException>(() => _store.RecordGoalAnswer(step, call.Sequence));
        var receipt = _store.Append(_id, new("tool", "OK", ToolCallId: "a"));
        Assert.Throws<InvalidOperationException>(() => _store.RecordGoalAnswer(step, receipt.Sequence));
        var answer = _store.Append(_id, new("assistant", "Ready"));
        var judgment = _store.RecordGoalAnswer(step, answer.Sequence);
        Assert.Throws<InvalidOperationException>(() => _store.RecordGoalAnswer(judgment, answer.Sequence));
        _store.Append(_id, new("user", "New request"));
        Assert.Throws<InvalidOperationException>(() => _store.FinishGoalTurn(judgment, "done", "Late"));
        Assert.Equal(judgment.Goal.Revision, _store.GetGoal(_id)!.Revision);
        var stopped = _store.StopGoalRun(judgment, "Changed");
        Assert.Equal(answer.Sequence, stopped.LastAnswerSequence);
    }

    [Fact]
    public void ASecondFinalAssistantCannotBeSubstitutedAndAnInterveningTurnStopsTheNextCharge()
    {
        var step = _store.ChargeGoalTurn(Start());
        var one = _store.Append(_id, new("assistant", "First"));
        var two = _store.Append(_id, new("assistant", "Second"));
        Assert.Throws<InvalidOperationException>(() => _store.RecordGoalAnswer(step, one.Sequence));
        Assert.Throws<InvalidOperationException>(() => _store.RecordGoalAnswer(step, two.Sequence));
        var paused = _store.StopGoalRun(step, "Conflict");
        var active = _store.BeginGoalRun(_id, paused.Revision, 3);
        _store.Append(_id, new("user", "Intervening"));
        Assert.Throws<InvalidOperationException>(() => _store.ChargeGoalTurn(active));
        var stopped = _store.StopGoalRun(active, "Conflict");
        var next = _store.FinishGoalTurn(Answer(_store.BeginGoalRun(_id, stopped.Revision)), "continue", "More");
        _store.Append(_id, new("user", "Incoming message"));
        Assert.Throws<InvalidOperationException>(() => _store.ChargeGoalTurn(next));
        Assert.Equal(next.Goal.TotalTurns, _store.GetGoal(_id)!.TotalTurns);
    }

    [Fact]
    public void CompressionBeforeAnAnswerIsAllowedButAnInterveningHandoffRequiresReview()
    {
        var original = _store.Append(_id, new("user", "Older question"));
        var charged = _store.ChargeGoalTurn(Start());
        _store.Compact(_id, original.Sequence, new("user", "First handoff"));
        var reply = _store.Append(_id, new("assistant", "Report"));
        var answered = _store.RecordGoalAnswer(charged, reply.Sequence);
        var next = _store.FinishGoalTurn(answered, "continue", "Another turn");

        _store.Compact(_id, original.Sequence, new("user", "Revised handoff"));
        Assert.Throws<InvalidOperationException>(() => _store.ChargeGoalTurn(next));
        Assert.Equal(1L, _store.GetGoal(_id)!.TotalTurns);
        var paused = _store.StopGoalRun(next, "Review context");
        var resumed = _store.BeginGoalRun(_id, paused.Revision);
        var last = Answer(resumed);
        _store.Compact(_id, reply.Sequence, new("user", "Later handoff"));
        Assert.Throws<InvalidOperationException>(() => _store.FinishGoalTurn(last, "done", "Superseded"));
        Assert.Equal(last.Goal.Revision, _store.GetGoal(_id)!.Revision);
    }

    [Fact]
    public void QueuedInputPreventsAdmissionAndContinuationWithoutBeingConsumed()
    {
        var goal = _store.SetGoal(_id, "Task", 5);
        var held = _store.EnqueueInput(_id, "Manual review", []);
        Assert.Throws<InvalidOperationException>(() => _store.BeginGoalRun(_id, goal.Revision));
        _store.RemoveQueuedInput(_id, held.Id);
        var run = _store.BeginGoalRun(_id, goal.Revision);
        held = _store.EnqueueInput(_id, "Before charge", []);
        Assert.Throws<InvalidOperationException>(() => _store.ChargeGoalTurn(run));
        Assert.Equal(0, _store.GetGoal(_id)!.TurnsUsed);
        _store.RemoveQueuedInput(_id, held.Id);
        var answered = Answer(run);
        held = _store.EnqueueInput(_id, "During review", []);
        var state = _store.FinishGoalTurn(answered, "continue", "Next").Goal;
        Assert.Equal(GoalStatus.Paused, state.Status);
        Assert.Contains("queued input", state.Reason);
        Assert.Equal(held.Id, Assert.Single(_store.QueuedInputs(_id)).Id);
        Assert.Equal(1L, state.TotalTurns);
    }

    [Theory]
    [InlineData("blocked", null)]
    [InlineData("needs_user", null)]
    [InlineData("needs_external", null)]
    [InlineData("error", null)]
    [InlineData("wait", 1)]
    [InlineData("wait", 1800)]
    public void BlockersAndWaitsAlwaysRequireExplicitResumption(string verdict, int? seconds)
    {
        var paused = _store.FinishGoalTurn(Answer(Start()), verdict, "Check first", seconds).Goal;
        Assert.Equal(GoalStatus.Paused, paused.Status);
        _store.Dispose();
        using var other = new SessionStore(Database, "work");
        var saved = other.GetGoal(_id)!;
        Assert.Equal(GoalStatus.Paused, saved.Status);
        Assert.Equal(seconds, saved.WaitSeconds);
        Assert.Equal(verdict, saved.Verdict);
        Assert.Equal("Check first", saved.Reason);
        Assert.Equal(paused.LastAnswerSequence, saved.LastAnswerSequence);
        var resumed = other.BeginGoalRun(_id, saved.Revision);
        Assert.Null(resumed.Goal.WaitSeconds);
        Assert.Equal(1, resumed.Goal.TurnsUsed);
    }

    [Theory]
    [InlineData("yes", null)]
    [InlineData("wait", null)]
    [InlineData("wait", 0)]
    [InlineData("wait", 1801)]
    [InlineData("continue", 30)]
    public void InvalidJudgmentsCannotAdvanceTheState(string verdict, int? waitSeconds)
    {
        var answered = Answer(Start());
        Assert.Throws<ArgumentException>(() => _store.FinishGoalTurn(answered, verdict, "Reason", waitSeconds));
        Assert.Equal(answered.Goal.Revision, _store.GetGoal(_id)!.Revision);
    }

    [Fact]
    public void GoalsNeverCrossProfilesApiChatsBranchesOrExportedTranscripts()
    {
        var first = _store.Append(_id, new("user", "Visible question"));
        var goal = _store.SetGoal(_id, "Private goal marker", 3);
        using var other = new SessionStore(Database, "other");
        Assert.Null(other.GetGoal(_id));
        Assert.Throws<KeyNotFoundException>(() => other.EditGoal(_id, goal.Revision, "Alien"));
        Assert.Throws<KeyNotFoundException>(() => other.BeginGoalRun(_id, goal.Revision));
        Assert.Throws<KeyNotFoundException>(() => other.ClearGoal(_id, goal.Revision));
        var api = _store.Create(apiManaged: true);
        Assert.Throws<InvalidOperationException>(() => _store.SetGoal(api.Id, "Secret", 1));
        Assert.Null(_store.GetGoal(api.Id));
        Assert.Null(_store.GetGoal(_store.Branch(_id).Id));
        Assert.Null(_store.GetGoal(_store.BranchBefore(_id, first.Sequence).Id));
        string json = _store.ExportJson(_id);
        Assert.DoesNotContain(goal.Objective, json);
        Assert.Null(_store.GetGoal(_store.ImportJson(json).Id));
        _store.Archive(_id, true);
        Assert.Throws<InvalidOperationException>(() => _store.BeginGoalRun(_id, goal.Revision));
        Assert.Throws<InvalidOperationException>(() => _store.ClearGoal(_id, goal.Revision));
        _store.Archive(_id, false);
        _store.Delete(_id);
        Assert.Null(_store.GetGoal(_id));
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM session_goals";
        Assert.Equal(0L, cmd.ExecuteScalar());
    }

    [Fact]
    public void InvalidLimitsAndEmptyTextLeaveThePreviousRevisionIntact()
    {
        var valid = _store.SetGoal(_id, new string('a', 4000), 250,
            Enumerable.Repeat(new string('b', 250), 16).ToArray());
        foreach (var budget in new[] { 0, 251 })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => _store.BeginGoalRun(_id, valid.Revision, budget));
            Assert.Throws<ArgumentOutOfRangeException>(() => _store.EditGoal(_id, valid.Revision, "Text", [], budget));
        }
        foreach (string invalid in new[] { " ", "Bad\0value", "Bad\u202evalue", "Bad\u2066value", new string('a', 4001), " " + valid.Objective })
            Assert.ThrowsAny<ArgumentException>(() => _store.EditGoal(_id, valid.Revision, invalid));
        foreach (string[] invalid in new[] { new[] { " " }, Enumerable.Repeat("x", 17).ToArray(),
                     new[] { new string('x', 4000), "x" }, new[] { new string('x', 3999), " x" } })
            Assert.ThrowsAny<ArgumentException>(() => _store.EditGoal(_id, valid.Revision, "OK", invalid));
        Assert.Equal(valid.Revision, _store.GetGoal(_id)!.Revision);
    }
}
