using Microsoft.Data.Sqlite;

namespace Hermes.Routines.Tests;

public sealed partial class RoutineSchedulerTests
{
    private RoutineScheduler Linked(Func<Routine, RoutineExecution, CancellationToken, Task<string>> callback) =>
        new(Database, callback, _clock);

    private const string Chat = "abc12345678901234567890123456789";

    [Fact]
    public async Task InboxSharesReadStateAcrossHostsAndKeepsTheOriginalName()
    {
        string? linkedRun = null;
        var first = Linked((_, execution, _) =>
        {
            linkedRun = execution.RunId;
            execution.LinkSession(Chat);
            return Task.FromResult("A report.");
        });
        var second = Open();
        var job = first.Create(new("Morning", "Brief", "1h"));
        Assert.Empty(second.Inbox());
        var run = await first.RunNowAsync(job.Id, Token);
        Assert.Equal(linkedRun, run.Id);
        Assert.Equal(job.Name, run.RoutineName);
        Assert.Equal(Chat, run.SessionId);
        Assert.True(run.Unread);
        Assert.Equal(run, Assert.Single(second.Inbox()));
        Assert.Equal(run, second.GetInboxItem(run.Id));
        Assert.Equal(run, Assert.Single(second.History(job.Id)));
        Assert.Equal(1, second.UnreadCount());
        first.Update(job.Id, job.Draft with { Name = "Renamed" });
        Assert.Equal("Morning", Assert.Single(second.Inbox()).RoutineName);

        Assert.True(second.MarkRead(run.Id));
        Assert.True(second.MarkRead(run.Id));
        Assert.Empty(first.Inbox(unreadOnly: true));
        Assert.Equal(0, first.UnreadCount());
        Assert.False(Assert.Single(Open().History(job.Id)).Unread);
        Assert.Equal(run with { Unread = false }, first.GetInboxItem(run.Id));
        Assert.True(Open().MarkRead(run.Id, read: false));
        Assert.Equal(run, Assert.Single(first.Inbox(unreadOnly: true)));
        Assert.Equal(1, second.MarkAllRead());
        Assert.Equal(0, second.MarkAllRead());
        Assert.False(Assert.Single(Open().Inbox()).Unread);

        Assert.True(first.Delete(job.Id));
        Assert.Null(second.GetInboxItem(run.Id));
        Assert.Empty(second.Inbox());
        Assert.Equal(0, second.UnreadCount());
        Assert.False(second.MarkRead(run.Id, read: false));
        Assert.Empty(second.History(job.Id));
    }

    [Fact]
    public async Task InboxIsOrderedByCompletionAndNeverAdvertisesAnActiveChat()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Linked(async (job, context, token) =>
        {
            context.LinkSession(Chat);
            started.SetResult(context.RunId);
            await gate.Task.WaitAsync(token);
            return job.Prompt;
        });
        var second = Open();
        var early = first.Create(new("Long job", "Wait for completion", "1h"));
        var late = second.Create(new("Short job", "Short result", "1h"));
        var pending = first.RunNowAsync(early.Id, Token);
        string id = await started.Task.WaitAsync(Token);
        var active = Assert.Single(second.History(early.Id));
        Assert.Equal(id, active.Id);
        Assert.Equal(RoutineRunStatus.Running, active.Status);
        Assert.Null(active.SessionId);
        Assert.False(active.Unread);
        Assert.Null(second.GetInboxItem(id));
        Assert.False(second.MarkRead(id));
        Assert.False(second.MarkRead(id, false));
        Assert.Empty(second.Inbox());
        Assert.Equal(0, second.UnreadCount());
        _clock.Advance(TimeSpan.FromMinutes(1));
        var quick = await second.RunNowAsync(late.Id, Token);
        Assert.Equal(1, second.MarkAllRead());
        _clock.Advance(TimeSpan.FromMinutes(1));
        gate.SetResult();
        var slow = await pending;
        Assert.Equal(Chat, slow.SessionId);
        Assert.Equal([slow.Id, quick.Id], second.Inbox().Select(row => row.Id));
        Assert.Equal(1, second.UnreadCount());
        Assert.Equal(slow, Assert.Single(first.Inbox(unreadOnly: true)));
    }

    [Fact]
    public async Task SearchAndPagingUseFullRedactedResultsAndLiteralTerms()
    {
        var full = new string('a', 690) + " résumé _ 20%";
        var first = Open((job, _) => job.Name.StartsWith("Fail", StringComparison.Ordinal)
            ? throw new InvalidOperationException("Bad request. password=private-value")
            : Task.FromResult(full));
        var job = first.Create(new("RÉSUMÉ 1", "Job", "1h"));
        var other = first.Create(new("Failure token=private-value", "Retry", "1h"));
        var a = await first.RunNowAsync(job.Id, Token);
        var b = await first.RunNowAsync(other.Id, Token);
        var c = await first.RunNowAsync(job.Id, Token);
        Assert.Equal([c.Id, b.Id, a.Id], first.Inbox().Select(item => item.Id));
        Assert.Equal([c.Id, a.Id], first.Inbox(routineId: job.Id).Select(item => item.Id));
        Assert.Equal([c.Id, a.Id], first.Inbox(status: RoutineRunStatus.Succeeded).Select(item => item.Id));
        Assert.Equal(b, Assert.Single(first.Inbox(status: RoutineRunStatus.Failed)));
        Assert.DoesNotContain("private-value", b.RoutineName);
        Assert.DoesNotContain("private-value", b.Error!);
        Assert.Equal(b, Assert.Single(first.Inbox(query: "bad REQUEST")));
        Assert.Equal(b, Assert.Single(first.Inbox(query: "failure")));
        Assert.Equal(b, Assert.Single(first.Inbox(limit: 1, offset: 1)));
        Assert.Empty(first.Inbox(offset: 3));
        Assert.Empty(first.Inbox(query: "private-value"));
        Assert.Empty(first.Inbox(query: "' OR 1=1 --"));
        Assert.Equal(2, first.Inbox(query: "résumé 1").Count);
        Assert.Equal(2, first.Inbox(query: "RÉSUMÉ _ 20%").Count);
        Assert.Equal(2, first.Inbox(query: "_").Count);
        var preview = Assert.Single(first.Inbox(query: "20%", limit: 1));
        Assert.Equal(new string('a', 640), preview.Output);
        Assert.Equal(full, first.GetInboxItem(preview.Id)!.Output);
        Assert.Equal(c, first.History(job.Id, 1)[0]);
        Assert.Equal(3, first.UnreadCount());
        Assert.Equal(2, first.MarkAllRead(job.Id));
        Assert.Equal(0, first.MarkAllRead(job.Id));
        Assert.Equal(b, Assert.Single(first.Inbox(unreadOnly: true)));
        Assert.Equal(1, first.UnreadCount());
    }

    [Theory]
    [InlineData("[SILENT]")]
    [InlineData("[silent] More text")]
    [InlineData("NO_REPLY")]
    [InlineData("NO REPLY.\nNothing changed")]
    [InlineData("No changes\nNO_REPLY")]
    [InlineData("[静默]")]
    [InlineData("[沉默]")]
    [InlineData("[审核]")]
    [InlineData("SILENT")]
    [InlineData("[SILEN")]
    [InlineData("[SILNET]")]
    [InlineData("\u200b[SILENT]")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SilentResponsesRemainInHistoryWithoutAnInboxNotification(string reply)
    {
        var scheduler = Open((_, _) => Task.FromResult(reply));
        var job = scheduler.Create(new("Quiet", "Try", "in 1h"));
        var run = await scheduler.RunNowAsync(job.Id, Token);
        Assert.Equal(RoutineRunStatus.Succeeded, run.Status);
        Assert.False(run.Unread);
        Assert.Empty(scheduler.Inbox());
        Assert.Null(scheduler.GetInboxItem(run.Id));
        Assert.False(scheduler.MarkRead(run.Id, false));
        Assert.Equal(0, scheduler.MarkAllRead());
        var again = Open();
        Assert.Equal(run, Assert.Single(again.History(job.Id)));
        Assert.Equal(0, again.UnreadCount());
        Assert.Empty(again.Inbox());
    }

    [Fact]
    public async Task ARealReportContainingAMarkerInProseIsStillVisible()
    {
        var scheduler = Open();
        var job = scheduler.Create(new("Mail", "The documentation mentions [SILENT] and NO_REPLY as examples.", "in 1h"));
        var run = await scheduler.RunNowAsync(job.Id, Token);
        Assert.Equal(run, Assert.Single(scheduler.Inbox()));
        Assert.Equal(job.Prompt, run.Output);
    }

    [Fact]
    public async Task MissedSlotsRemainInHistoryAndOnlyAnActualAttemptCanEnterTheInbox()
    {
        var first = Open();
        var expired = first.Create(new("Old", "Check", "in 1m"));
        _clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(0, await first.TickAsync(Token));
        var missed = Assert.Single(first.History(expired.Id));
        Assert.Equal(RoutineRunStatus.Missed, missed.Status);
        Assert.False(missed.Unread);
        Assert.False(first.MarkRead(missed.Id, false));
        Assert.Empty(first.Inbox());
        first.Rearm(expired.Id, "in 1m");
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await first.TickAsync(Token));
        var entry = Assert.Single(first.Inbox());
        Assert.False(entry.Manual);
        Assert.True(entry.Unread);
        Assert.Equal(2, first.History(expired.Id).Count);
        Assert.Equal(entry, Assert.Single(Open().Inbox()));
    }
}
