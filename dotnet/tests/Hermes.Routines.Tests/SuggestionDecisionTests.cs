using Microsoft.Data.Sqlite;

namespace Hermes.Routines.Tests;

public sealed partial class RoutineSchedulerTests
{
    private static async Task<T[]> RaceSuggestions<T>(params Func<T>[] contenders)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<T> Compete(Func<T> operation)
        {
            await gate.Task.WaitAsync(Token);
            return operation();
        }

        var waiting = contenders.Select(Compete).ToArray();
        gate.SetResult();
        return await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(30), Token);
    }

    [Fact]
    public async Task ConcurrentDuplicateOffersAndAcceptancesReturnOneDurableJob()
    {
        var a = Open();
        var b = Open();
        var draft = new RoutineDraft("Report", "Check the release.", "every 30m");
        var pending = await RaceSuggestions<RoutineSuggestion?>(
            () => a.Suggest("Title", "", "usage", "one", draft),
            () => b.Suggest("Title", "", "usage", "one", draft));
        var item = Assert.Single(pending, row => row != null)!;
        var original = a.FindSuggestion(item.Id)!;
        var left = a.ReviewSuggestion(original);
        var right = b.ReviewSuggestion(b.FindSuggestion(item.Id)!);
        var ids = await RaceSuggestions(() => a.CommitCreation(left), () => b.CommitCreation(right),
            () => a.CommitCreation(left));
        var job = Assert.Single(Open().List());
        Assert.All(ids, id => Assert.Equal(job.Id, id));
        Assert.False(a.DismissSuggestion(original));
        Assert.Equal(job.Id, b.AcceptedRoutineId(item.Id));
        Assert.Empty(a.Suggestions());
        Assert.False(b.CanSuggest("one"));
        Assert.Null(a.Suggest("Again", "", "usage", "one", draft));
        Assert.Single(a.AcceptedSuggestionIds());
        Assert.Empty(a.History(job.Id));
    }

    [Fact]
    public async Task ConcurrentAcceptAndDismissCanSettleOnlyOnce()
    {
        var a = Open();
        var b = Open();
        var pending = Offer(a);
        var commit = a.ReviewSuggestion(pending);
        var dismissal = b.FindSuggestion(pending.Id)!;
        string? Accept()
        {
            try { return a.CommitCreation(commit); }
            catch (InvalidOperationException) { return null; }
        }

        var results = await RaceSuggestions<string?>(Accept, () => b.DismissSuggestion(dismissal) ? "dismissed" : null);
        var winner = Assert.Single(results, item => item != null);
        var reopened = Open();
        Assert.Empty(reopened.Suggestions());
        Assert.False(reopened.CanSuggest(pending.DedupKey));
        if (winner == "dismissed")
        {
            Assert.Null(reopened.AcceptedRoutineId(pending.Id));
            Assert.Empty(reopened.List());
            Assert.Throws<InvalidOperationException>(() => a.CommitCreation(commit));
        }
        else
        {
            Assert.Equal(winner, reopened.AcceptedRoutineId(pending.Id));
            Assert.Equal(winner, Assert.Single(reopened.List()).Id);
        }
    }

    [Fact]
    public void FailureAfterJobInsertRollsBackBothSidesAndAllowsTheOriginalDecision()
    {
        var scheduler = Open();
        var pending = Offer(scheduler);
        var approved = scheduler.ReviewSuggestion(pending);
        Sql("""
            CREATE TRIGGER injected_failure BEFORE UPDATE ON routine_suggestions
            WHEN EXISTS (SELECT 1 FROM routines WHERE id=NEW.routine_id)
            BEGIN
                SELECT RAISE(ABORT, 'after insertion');
            END;
            """);
        var error = Assert.Throws<SqliteException>(() => scheduler.CommitCreation(approved));
        Assert.Contains("after insertion", error.Message);
        var recovered = Open();
        Assert.Empty(recovered.List());
        Assert.Null(recovered.AcceptedRoutineId(pending.Id));
        Assert.Equal(pending.Id, Assert.Single(recovered.Suggestions()).Id);
        Sql("DROP TRIGGER injected_failure");
        string id = scheduler.CommitCreation(approved);
        var restarted = Open();
        Assert.Equal(id, Assert.Single(restarted.List()).Id);
        Assert.Equal(id, restarted.AcceptedRoutineId(pending.Id));
        Assert.Empty(restarted.Suggestions());
    }

    [Fact]
    public void ClearedReceiptsCannotRebindOldReviewsEvenAfterDeletionAndANewOffer()
    {
        var a = Open();
        var b = Open();
        var first = Offer(a);
        var accepted = a.ReviewSuggestion(first);
        var late = b.ReviewSuggestion(b.FindSuggestion(first.Id)!);
        var stale = b.ReviewSuggestion(b.FindSuggestion(first.Id)!);
        var dismissed = Offer(a, "dismissed");
        Assert.True(a.DismissSuggestion(dismissed));
        var untouched = Offer(b, "untouched");

        string original = a.CommitCreation(accepted);
        Assert.True(b.Delete(original));
        Assert.Equal(original, Open().AcceptedRoutineId(first.Id));
        Assert.Equal(original, b.CommitCreation(late));
        Assert.Empty(a.List());

        Assert.Equal(1, a.ClearAcceptedSuggestions(a.AcceptedSuggestionIds()));
        Assert.Null(a.AcceptedRoutineId(first.Id));
        Assert.False(b.CanSuggest("dismissed"));
        Assert.True(a.CanSuggest(first.DedupKey));
        var replacement = Offer(a);
        Assert.NotEqual(first.Id, replacement.Id);
        Assert.Equal(original, a.CommitCreation(accepted));
        Assert.Equal(original, b.CommitCreation(late));
        Assert.Throws<InvalidOperationException>(() => b.CommitCreation(stale));
        Assert.Empty(b.List());
        Assert.Equal([untouched.Id, replacement.Id], b.Suggestions().Select(p => p.Id));
    }

    [Fact]
    public void ClearingRequiresTheExactAcceptedSetAndNeverDeletesJobsOrDismissals()
    {
        var scheduler = Open();
        var first = Offer(scheduler);
        string firstId = scheduler.CommitCreation(scheduler.ReviewSuggestion(first));
        var previous = scheduler.AcceptedSuggestionIds();
        Assert.Equal([first.Id], previous);
        var other = Open();
        var second = Offer(other, "another");
        string secondId = other.CommitCreation(other.ReviewSuggestion(second));
        Assert.True(other.DismissSuggestion(Offer(other, "dismissed")));
        Assert.Throws<InvalidOperationException>(() => scheduler.ClearAcceptedSuggestions(previous));
        Assert.Equal(secondId, scheduler.AcceptedRoutineId(second.Id));
        var current = scheduler.AcceptedSuggestionIds();
        Assert.Equal([second.Id, first.Id], current);
        Assert.Equal(2, scheduler.ClearAcceptedSuggestions(current));
        Assert.Equal(0, scheduler.ClearAcceptedSuggestions([]));
        Assert.Throws<InvalidOperationException>(() => other.ClearAcceptedSuggestions(current));
        Assert.Null(other.AcceptedRoutineId(first.Id));
        Assert.NotNull(other.Get(firstId));
        Assert.NotNull(other.Get(secondId));
        Assert.False(Open().CanSuggest("dismissed"));
    }

    [Fact]
    public void BoundedHistoryDoesNotRecreateAnEvictedJobOrRetainResolvedPrompts()
    {
        var scheduler = Open();
        var other = Open();
        var first = Offer(scheduler);
        var approved = scheduler.ReviewSuggestion(first);
        var late = other.ReviewSuggestion(other.FindSuggestion(first.Id)!);
        string original = scheduler.CommitCreation(approved);
        Assert.True(scheduler.Delete(original));
        for (int i = 1; i <= 100; ++i)
            Assert.True(scheduler.DismissSuggestion(Offer(scheduler, "candidate-" + i)));

        Assert.Empty(other.AcceptedSuggestionIds());
        Assert.True(other.CanSuggest(first.DedupKey));
        Assert.False(other.CanSuggest("candidate-1"));
        Assert.Equal(original, scheduler.CommitCreation(approved));
        Assert.Throws<InvalidOperationException>(() => other.CommitCreation(late));
        Assert.Empty(other.List());
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT count(*), count(body) FROM routine_suggestions";
        using var rows = command.ExecuteReader();
        Assert.True(rows.Read());
        Assert.Equal(100, rows.GetInt32(0));
        Assert.Equal(0, rows.GetInt32(1));
    }

    [Fact]
    public void ModifiedProposalCannotBeAppliedOrDismissedUsingAnEarlierSnapshot()
    {
        var scheduler = Open();
        var item = Offer(scheduler);
        var reviewed = scheduler.ReviewSuggestion(item);
        Sql("UPDATE routine_suggestions SET body=replace(body, 'Weekly summary', 'different-private-title')");
        Assert.Throws<InvalidOperationException>(() => scheduler.CommitCreation(reviewed));
        Assert.Throws<InvalidOperationException>(() => scheduler.ReviewSuggestion(item));
        Assert.False(scheduler.DismissSuggestion(item));
        Assert.Empty(scheduler.List());
        var error = Assert.Throws<InvalidDataException>(() => Open().Suggestions());
        Assert.DoesNotContain("different-private-title", error.Message);
    }
}
