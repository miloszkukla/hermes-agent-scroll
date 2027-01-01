using Microsoft.Data.Sqlite;

namespace Hermes.Routines.Tests;

public sealed partial class RoutineSchedulerTests
{
    [Theory]
    [InlineData("")]
    [InlineData("00000000000000000000000000000000")]
    [InlineData("ABC12345678901234567890123456789")]
    [InlineData("abc12345-6789-0123-4567-890123456789")]
    [InlineData("abc12345678901234567890123456789 ")]
    [InlineData("https://example.invalid/chat")]
    [InlineData("../other-profile")]
    public async Task OnlyAnExplicitNativeChatIdCanBecomeALink(string invalid)
    {
        Exception? rejected = null;
        var scheduler = Linked((_, context, _) =>
        {
            rejected = Record.Exception(() => context.LinkSession(invalid));
            return Task.FromResult("Open this chat " + Chat);
        });
        var job = scheduler.Create(new("Result", "Do it", "every 1h"));
        var result = await scheduler.RunNowAsync(job.Id, Token);
        Assert.IsType<ArgumentException>(rejected);
        Assert.Equal(RoutineRunStatus.Succeeded, result.Status);
        Assert.Null(result.SessionId);
        Assert.Null(Assert.Single(Open().Inbox()).SessionId);
    }

    [Fact]
    public async Task LinkIsSingleUseEvenAcrossHostsAndCannotBeSwitchedOrAttachedAfterReturn()
    {
        RoutineExecution? late = null;
        Exception? duplicate = null, reused = null;
        var first = Linked((_, context, _) =>
        {
            context.LinkSession(Chat);
            duplicate = Record.Exception(() => context.LinkSession(Guid.NewGuid().ToString("N")));
            return Task.FromResult("First");
        });
        var second = Linked((_, context, _) =>
        {
            reused = Record.Exception(() => context.LinkSession(Chat));
            late = context;
            return Task.FromResult("Second");
        });
        var job = first.Create(new("Single use", "Report", "every hour"));
        var a = await first.RunNowAsync(job.Id, Token);
        var b = await second.RunNowAsync(job.Id, Token);
        Assert.IsType<InvalidOperationException>(duplicate);
        Assert.IsType<InvalidOperationException>(reused);
        Assert.NotNull(late);
        Assert.Throws<InvalidOperationException>(() => late.LinkSession(Guid.NewGuid().ToString("N")));
        Assert.Equal(Chat, second.GetInboxItem(a.Id)!.SessionId);
        Assert.Null(first.GetInboxItem(b.Id)!.SessionId);
        Assert.Equal([null, Chat], Open().Inbox().Select(item => item.SessionId));
    }

    [Fact]
    public async Task FailureAfterCreatingTheChatKeepsTheLinkAndRedactsTheFailure()
    {
        var scheduler = Linked((_, context, _) =>
        {
            context.LinkSession(Chat);
            throw new InvalidOperationException("Failed to deliver. token=private-value");
        });
        var job = scheduler.Create(new("Report", "Try", "in 2h"));
        var run = await scheduler.RunNowAsync(job.Id, Token);
        Assert.Equal(RoutineRunStatus.Failed, run.Status);
        Assert.Equal(Chat, run.SessionId);
        Assert.True(run.Unread);
        Assert.DoesNotContain("private-value", run.Error!);
        Assert.Equal(run, Assert.Single(Open().Inbox()));
        Assert.True(scheduler.MarkRead(run.Id));
        Assert.False(Open().GetInboxItem(run.Id)!.Unread);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task PriorDatabasesUpgradeWithoutReplayingOrBadgingHistoricalResults(int version)
    {
        var scheduler = Open();
        var job = scheduler.Create(new("Migrated", "Open chat " + Chat, "every 1h"));
        var a = await scheduler.RunNowAsync(job.Id, Token);
        scheduler.Update(job.Id, job.Draft with { Prompt = "NO_REPLY" });
        var b = await scheduler.RunNowAsync(job.Id, Token);
        var before = scheduler.Get(job.Id);
        Sql("DROP TABLE routine_inbox; PRAGMA user_version = " + version + ";" +
            (version == 0 ? "PRAGMA application_id = 0;" : ""));

        int attempts = 0;
        var upgraded = Open((_, _) =>
        {
            attempts++;
            return Task.FromResult("Fresh");
        });
        Assert.Equal(0, attempts);
        Assert.Equal(before, upgraded.Get(job.Id));
        Assert.Equal(0, upgraded.UnreadCount());
        Assert.Null(upgraded.GetInboxItem(b.Id));
        Assert.Equal(a with { Unread = false }, Assert.Single(upgraded.Inbox()));
        Assert.Equal(2, upgraded.History(job.Id).Count);
        Assert.Null(Assert.Single(upgraded.Inbox()).SessionId);
        Assert.True(upgraded.MarkRead(a.Id, read: false));
        var fresh = await upgraded.RunNowAsync(job.Id, Token);
        Assert.Equal(1, attempts);
        Assert.Equal(2, Open().UnreadCount());
        Assert.Equal([fresh.Id, a.Id], Open().Inbox().Select(item => item.Id));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task FailedInboxWriteRollsBackTheResultAndRecoveryDoesNotRepeatTheCallback()
    {
        int calls = 0;
        var first = Linked((_, execution, _) =>
        {
            calls++;
            execution.LinkSession(Chat);
            return Task.FromResult("Would have been delivered");
        });
        var job = first.Create(new("Atomic", "Check", "every 1h"));
        Sql("""
            CREATE TRIGGER reject_result BEFORE UPDATE OF delivered_at ON routine_inbox
            BEGIN
                SELECT RAISE(ABORT, 'simulated failure');
            END;
            """);
        _clock.Advance(TimeSpan.FromHours(1));
        await Assert.ThrowsAsync<SqliteException>(() => first.RunNowAsync(job.Id, Token));
        Assert.Equal(1, calls);
        Assert.False(first.Get(job.Id)!.Paused);
        var active = Assert.Single(first.History(job.Id));
        Assert.Equal(RoutineRunStatus.Running, active.Status);
        Assert.Null(active.Output);
        Assert.Null(active.SessionId);
        Assert.Empty(first.Inbox());
        Assert.Equal(0, first.UnreadCount());
        Sql("DROP TRIGGER reject_result;");

        var reopened = Open((_, _) =>
        {
            calls++;
            return Task.FromResult("Should not run");
        });
        var recovered = Assert.Single(reopened.Inbox());
        Assert.Equal(active.Id, recovered.Id);
        Assert.Equal(RoutineRunStatus.Interrupted, recovered.Status);
        Assert.Equal(Chat, recovered.SessionId);
        Assert.True(recovered.Unread);
        Assert.True(reopened.Get(job.Id)!.Paused);
        _clock.Advance(TimeSpan.FromHours(4));
        Assert.Equal(0, await reopened.TickAsync(Token));
        Assert.Equal(1, calls);
        Assert.Equal(recovered, Assert.Single(Open().Inbox()));
    }

    [Fact]
    public async Task APreexistingCancellationWinsOverACompletedAnswerAndRetainsItsRealLink()
    {
        var controller = Open();
        var worker = Linked((job, context, _) =>
        {
            context.LinkSession(Chat);
            controller.Cancel(job.Id);
            return Task.FromResult("Discard this result");
        });
        var job = worker.Create(new("Cancellation", "Work", "every 1h"));
        var result = await worker.RunNowAsync(job.Id, Token);
        Assert.Equal(RoutineRunStatus.Cancelled, result.Status);
        Assert.Null(result.Output);
        Assert.Equal(Chat, result.SessionId);
        Assert.Equal(result, Assert.Single(controller.Inbox()));
        Assert.True(result.Unread);
    }

    [Fact]
    public async Task InvalidStoredLinksAndMismatchedMetadataFailClosed()
    {
        var first = Linked((_, context, _) =>
        {
            context.LinkSession(Chat);
            return Task.FromResult("Result");
        });
        var job = first.Create(new("Tainted", "Work", "every 1h"));
        var run = await first.RunNowAsync(job.Id, Token);
        Sql("UPDATE routine_inbox SET session_id = 'https://unrelated.invalid/';");
        Assert.Null(Assert.Single(first.Inbox()).SessionId);
        Assert.Null(Assert.Single(first.History(job.Id)).SessionId);
        Assert.Null(first.GetInboxItem(run.Id)!.SessionId);
        Sql("UPDATE routine_inbox SET delivered_at = delivered_at + 1;");
        Assert.Empty(first.Inbox());
        Assert.Null(first.GetInboxItem(run.Id));
        Assert.False(first.MarkRead(run.Id));
        Assert.Equal(0, first.UnreadCount());
        Assert.Equal(0, first.MarkAllRead());
    }

    [Fact]
    public async Task TheInboxIsScopedToTheSelectedDatabase()
    {
        var first = Open();
        var job = first.Create(new("Private", "Work", "every 1h"));
        var run = await first.RunNowAsync(job.Id, Token);
        var isolated = new RoutineScheduler(Path.Join(_home.FullName, "other", "routines.db"),
            (_, _) => Task.FromResult("Other"));
        Assert.Null(isolated.GetInboxItem(run.Id));
        Assert.Empty(isolated.Inbox());
        Assert.False(isolated.MarkRead(run.Id));
        Assert.Equal(0, isolated.MarkAllRead());
        Assert.Equal(1, first.UnreadCount());
    }

    [Fact]
    public void InvalidQueriesAreRejectedBeforeOpeningTheStore()
    {
        var scheduler = Open();
        Assert.Throws<ArgumentOutOfRangeException>(() => scheduler.Inbox(limit: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => scheduler.Inbox(limit: 201));
        Assert.Throws<ArgumentOutOfRangeException>(() => scheduler.Inbox(offset: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => scheduler.Inbox(status: (RoutineRunStatus)1234));
        Assert.Throws<ArgumentException>(() => scheduler.Inbox(query: new string('a', 257)));
        Assert.Throws<ArgumentException>(() => scheduler.Inbox(routineId: " "));
        Assert.Throws<ArgumentException>(() => scheduler.GetInboxItem(""));
        Assert.Throws<ArgumentException>(() => scheduler.MarkRead(""));
        Assert.Throws<ArgumentException>(() => scheduler.MarkAllRead(" "));
        Assert.Empty(scheduler.Inbox(limit: 200, query: " "));
    }
}
