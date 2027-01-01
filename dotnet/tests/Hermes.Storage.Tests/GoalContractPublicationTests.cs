using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class GoalContractStorageTests
{
    private SessionGoal Publish((LiveBoundary Boundary, long Revision) review, long goalRevision,
        bool replace = true, SessionStore? writer = null) =>
        (writer ?? _store).PublishGoalContract(review.Boundary, review.Revision, goalRevision, "Review", ["A"], 3,
            _contract, replace, TestContext.Current.CancellationToken);

    private GoalRun Answer(GoalRun run)
    {
        var step = _store.ChargeGoalTurn(run);
        Assert.Equal(_contract, step.Goal.Contract);
        var rows = _store.AppendBatch(_id, [new("user", "Check"), new("assistant", "Report")]);
        var answered = _store.RecordGoalAnswer(step, rows[^1].Sequence);
        Assert.Equal(_contract, answered.Goal.Contract);
        return answered;
    }

    [Fact]
    public void PublicationPreservesPrivateDraftAndConversationAndNeedsCurrentGoalAndChatRevisions()
    {
        _store.SaveDraft(_id, "Unsent personal notes");
        var before = _store.Get(_id);
        var review = _store.ReviewModel(_id);
        Assert.Throws<InvalidOperationException>(() => Publish(review, 0, replace: false));
        var saved = Publish(review, 0);
        Assert.Equal(GoalStatus.Paused, saved.Status);
        Assert.Equal(_contract, saved.Contract);
        Assert.Equal(0, saved.TurnsUsed);
        Assert.Empty(_store.Messages(_id));
        Assert.Empty(_store.QueuedInputs(_id));
        Assert.Equal(before, _store.Get(_id));
        Assert.Throws<InvalidOperationException>(() => Publish(review, 0));
        Assert.Throws<InvalidOperationException>(() => Publish(review, saved.Revision));
        var current = _store.ReviewModel(_id);
        Assert.Throws<InvalidOperationException>(() => Publish(current, 0));
        using var concurrent = new SessionStore(Database, "work");
        var changed = concurrent.EditGoal(_id, saved.Revision, "New goal");
        Assert.Throws<InvalidOperationException>(() => Publish(current, saved.Revision, replace: false));
        Assert.Equal(changed.Revision, _store.GetGoal(_id)!.Revision);
        Assert.Equal("New goal", _store.GetGoal(_id)!.Objective);
    }

    [Fact]
    public void CreationAndClearingNeverRestoreAnOldAbsentGoalReview()
    {
        var review = _store.ReviewModel(_id);
        using var other = new SessionStore(Database, "work");
        var temporary = other.SetGoal(_id, "Brief objective", 1);
        other.ClearGoal(_id, temporary.Revision);
        var current = _store.ReviewModel(_id);
        Assert.Equal(review.Boundary, current.Boundary);
        Assert.True(current.Revision > review.Revision);
        Assert.Throws<InvalidOperationException>(() => Publish(review, 0));
        Assert.Null(_store.GetGoal(_id));
        var saved = Publish(current, 0);
        Assert.True(saved.Revision > temporary.Revision);
    }

    [Theory]
    [InlineData("queue")]
    [InlineData("archive")]
    [InlineData("model")]
    [InlineData("draft")]
    public void RevertingAChatChangeCannotReviveConsent(string action)
    {
        var review = _store.ReviewModel(_id);
        using var other = new SessionStore(Database, "work");
        switch (action)
        {
            case "queue":
                var held = other.EnqueueInput(_id, "Pending", []);
                Assert.Throws<InvalidOperationException>(() => Publish(_store.ReviewModel(_id), 0));
                Assert.Equal(held.Id, Assert.Single(other.QueuedInputs(_id)).Id);
                other.RemoveQueuedInput(_id, held.Id);
                break;
            case "archive":
                other.Archive(_id, true);
                Assert.Throws<InvalidOperationException>(() => Publish(review, 0));
                other.Archive(_id, false);
                break;
            case "model":
                other.SetModel(_id, "temporary");
                other.SetModel(_id, review.Boundary.Model);
                break;
            case "draft":
                other.SaveDraft(_id, "Temporary");
                other.SaveDraft(_id, "");
                break;
        }
        Assert.Equal(review.Boundary, _store.ReviewModel(_id).Boundary);
        Assert.Throws<InvalidOperationException>(() => Publish(review, 0));
        Assert.Null(_store.GetGoal(_id));
    }

    [Fact]
    public void OtherProfilesAndManagedOrChangedSessionsCannotPublish()
    {
        var review = _store.ReviewModel(_id);
        using var other = new SessionStore(Database, "personal");
        Assert.Throws<InvalidOperationException>(() => Publish(review, 0, writer: other));
        var managed = _store.Create("Shared", apiManaged: true);
        Assert.Throws<InvalidOperationException>(() => Publish((review.Boundary with
        {
            SessionId = managed.Id, CreatedAt = managed.CreatedAt
        }, review.Revision), 0));
        Assert.Null(_store.GetGoal(managed.Id));
        _store.Append(_id, new("user", "Another turn"));
        Assert.Throws<InvalidOperationException>(() => Publish(review, 0));
        var current = _store.ReviewModel(_id);
        Assert.Throws<InvalidOperationException>(() => Publish((review.Boundary, current.Revision), 0));
        Assert.Throws<InvalidOperationException>(() => Publish((current.Boundary with { Workspace = "/changed" },
            current.Revision), 0));
        Assert.Null(_store.GetGoal(_id));
    }

    [Fact]
    public void RunningLoopAndUnownedRunningGoalBlockPublicationEvenWithFreshRevisions()
    {
        var loop = _store.SetLoop(_id, "Loop", 60, 2);
        var active = _store.BeginLoopRun(_id, loop.Revision);
        Assert.Throws<InvalidOperationException>(() => Publish(_store.ReviewModel(_id), 0));
        _store.PauseLoop(_id, active.Loop.Revision);
        var saved = Publish(_store.ReviewModel(_id), 0);
        var step = _store.ChargeGoalTurn(_store.BeginGoalRun(_id, saved.Revision));
        var review = _store.ReviewModel(_id);
        Assert.Throws<InvalidOperationException>(() => Publish(review, step.Goal.Revision));
        _store.Dispose();
        using var reopened = new SessionStore(Database, "work");
        var orphan = reopened.GetGoal(_id)!;
        Assert.Equal(GoalStatus.Running, orphan.Status);
        Assert.Equal(_contract, orphan.Contract);
        Assert.Throws<InvalidOperationException>(() => Publish(reopened.ReviewModel(_id), orphan.Revision, false, reopened));
        var paused = reopened.PauseGoal(_id, orphan.Revision);
        Assert.Equal(1, paused.TurnsUsed);
        Assert.Equal(_contract, paused.Contract);
        var edited = Publish(reopened.ReviewModel(_id), paused.Revision, false, reopened);
        Assert.Equal(1, edited.TurnsUsed);
        Assert.Equal(_contract, edited.Contract);
    }

    [Fact]
    public void RunsKeepContractThroughContinuationAndCompletionAndExactEditPreservesAccounting()
    {
        var saved = Publish(_store.ReviewModel(_id), 0);
        var run = _store.BeginGoalRun(_id, saved.Revision);
        Assert.Equal(_contract, run.Goal.Contract);
        var next = _store.FinishGoalTurn(Answer(run), "continue", "Keep going");
        Assert.Equal(_contract, next.Goal.Contract);
        var done = _store.FinishGoalTurn(Answer(next), "done", "Verified");
        Assert.Equal(_contract, done.Goal.Contract);
        Assert.Equal(GoalStatus.Done, done.Goal.Status);
        Assert.Equal(_contract, _store.GetGoal(_id)!.Contract);

        var review = _store.ReviewModel(_id);
        var edited = _store.PublishGoalContract(review.Boundary, review.Revision, done.Goal.Revision,
            saved.Objective, saved.Criteria, saved.MaxTurns, null, false, TestContext.Current.CancellationToken);
        Assert.Null(edited.Contract);
        Assert.Equal(GoalStatus.Paused, edited.Status);
        Assert.Equal(2, edited.TurnsUsed);
        Assert.Equal(2, edited.TotalTurns);
        Assert.Equal(done.Goal.LastAnswerSequence, edited.LastAnswerSequence);
        Assert.Equal(done.Goal.CreatedAt, edited.CreatedAt);
        Assert.Null(edited.Verdict);
        Assert.Null(edited.Reason);
        Assert.Equal(saved.Criteria, edited.Criteria);

        var replaced = Publish(_store.ReviewModel(_id), edited.Revision);
        Assert.Equal(_contract, replaced.Contract);
        Assert.Equal(0, replaced.TotalTurns);
        Assert.Equal(0, replaced.TurnsUsed);
        Assert.Null(replaced.LastAnswerSequence);
    }

    [Theory]
    [InlineData("wait", 60)]
    [InlineData("blocked", null)]
    [InlineData("error", null)]
    [InlineData("needs_user", null)]
    [InlineData("needs_external", null)]
    public void PausedVerdictsAndInterruptedRunsKeepContract(string verdict, int? seconds)
    {
        var saved = Publish(_store.ReviewModel(_id), 0);
        var run = _store.BeginGoalRun(_id, saved.Revision);
        var result = _store.FinishGoalTurn(Answer(run), verdict, "Pending", seconds);
        var stored = _store.GetGoal(_id)!;
        Assert.Equal(result.Goal.Revision, stored.Revision);
        Assert.Equal(GoalStatus.Paused, stored.Status);
        Assert.Equal(seconds, stored.WaitSeconds);
        Assert.Equal(_contract, stored.Contract);
        var continued = _store.BeginGoalRun(_id, stored.Revision, 5);
        var stopped = _store.StopGoalRun(continued, "Interrupted");
        Assert.Equal(_contract, stopped.Contract);
        Assert.Equal(1, stopped.TotalTurns);
        Assert.Equal(0, stopped.TurnsUsed);
        Assert.Equal(_contract, _store.GetGoal(_id)!.Contract);
    }

    [Fact]
    public void SaveFailureRollsBackDeletionAndPriorRevision()
    {
        var original = Publish(_store.ReviewModel(_id), 0);
        var before = Payload();
        var review = _store.ReviewModel(_id);
        Sql("""
            CREATE TRIGGER reject_test_goal BEFORE INSERT ON session_goals
            BEGIN SELECT RAISE(FAIL,'Simulated write failure'); END;
            """);
        Assert.Throws<SqliteException>(() => Publish(review, original.Revision));
        Assert.Equal(original.Revision, _store.GetGoal(_id)!.Revision);
        Assert.Equal(before, Payload());
        Assert.Equal(review, _store.ReviewModel(_id));
    }

    [Fact]
    public void ExhaustedChatRevisionRollsBackInitialGoalInsertion()
    {
        Sql($"""
            INSERT INTO mixture_revisions(session_id,revision) VALUES('{_id}',9223372036854775807)
            ON CONFLICT(session_id) DO UPDATE SET revision=9223372036854775807
            """);
        var review = _store.ReviewModel(_id);
        Assert.Throws<InvalidOperationException>(() => Publish(review, 0));
        Assert.Null(_store.GetGoal(_id));
        Assert.Equal(review, _store.ReviewModel(_id));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CancellationBeforeOrDuringPublicationLeavesPriorStateIntact(bool existing, bool early)
    {
        var prior = existing ? Publish(_store.ReviewModel(_id), 0) : null;
        var review = _store.ReviewModel(_id);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        if (early) cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => _store.PublishGoalContract(review.Boundary, review.Revision,
            prior?.Revision ?? 0, "Different task", new CancelDuringCopy(cancel), 4, _contract, true, cancel.Token));
        Assert.Equal(prior?.Revision, _store.GetGoal(_id)?.Revision);
        Assert.Equal(review, _store.ReviewModel(_id));
    }

    private sealed class CancelDuringCopy(CancellationTokenSource cancel) : IReadOnlyList<string>
    {
        public int Count => 1;
        public string this[int index]
        {
            get
            {
                cancel.Cancel();
                return "New criterion";
            }
        }

        public IEnumerator<string> GetEnumerator() { yield return this[0]; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
