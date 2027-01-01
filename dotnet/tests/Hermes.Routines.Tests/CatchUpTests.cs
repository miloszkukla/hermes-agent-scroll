using Microsoft.Data.Sqlite;

namespace Hermes.Routines.Tests;

public sealed partial class RoutineSchedulerTests
{
    [Theory]
    [InlineData(false, null, 0, 6)]
    [InlineData(false, true, 1, 5)]
    [InlineData(true, false, 0, 6)]
    public async Task JobPolicyWinsOverProfileAndOnlyLiveDispatchConsumesARepeat(
        bool profile, bool? perJob, int runs, int missed)
    {
        var scheduler = Open();
        scheduler.CatchUpMissed = profile;
        var job = scheduler.Create(new("Reminder", "Check", "every 10m", Repeat: 1, CatchUp: perJob));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(runs, await scheduler.TickAsync(Token));
        var skipped = Assert.Single(scheduler.History(job.Id), r => r.Status == RoutineRunStatus.Missed);
        Assert.Equal(job.NextRunAt, skipped.ScheduledAt);
        Assert.Equal(missed, skipped.MissedCount);
        var reopened = Open();
        var result = reopened.Get(job.Id)!;
        Assert.Equal(runs, result.RunCount);
        Assert.Equal(runs > 0, result.Completed);
        Assert.Equal(0, await reopened.TickAsync(Token));
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1 - runs, await scheduler.TickAsync(Token));
        Assert.True(scheduler.Get(job.Id)!.Completed);
    }

    [Theory]
    [InlineData("every minute", true, 999)]
    [InlineData("every minute", false, 1000)]
    [InlineData("* * * * *", true, 999)]
    [InlineData("* * * * *", false, 1000)]
    public async Task LargeMissCountsReportTheCountingLimit(string schedule, bool catchUp, int expected)
    {
        var scheduler = Open();
        var job = scheduler.Create(new("Reminder", "Check", schedule, CatchUp: catchUp));
        _clock.Advance(TimeSpan.FromDays(7));
        Assert.Equal(catchUp ? 1 : 0, await scheduler.TickAsync(Token));
        var skipped = Assert.Single(scheduler.History(job.Id), r => r.Status == RoutineRunStatus.Missed);
        Assert.Equal(expected, skipped.MissedCount);
        Assert.Contains("Counting stopped at 1000", skipped.Error);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(1), scheduler.Get(job.Id)!.NextRunAt);
    }

    [Fact]
    public async Task TwoSchedulersBookTheSameSkippedSlotsOnlyOnce()
    {
        var app = Open();
        var cli = Open();
        var job = app.Create(new("Reminder", "Check", "every 1h", CatchUp: false));
        _clock.Advance(TimeSpan.FromHours(5));
        var counts = await Task.WhenAll(Task.Run(() => app.TickAsync(Token), Token), Task.Run(() => cli.TickAsync(Token), Token));
        Assert.Equal([0, 0], counts);
        var missed = Assert.Single(app.History(job.Id));
        Assert.Equal(5, missed.MissedCount);
        Assert.Equal(job.NextRunAt, missed.ScheduledAt);
        Assert.Equal(_clock.Start.AddHours(6), cli.Get(job.Id)!.NextRunAt);
    }

    [Fact]
    public async Task MissedDailySlotsFollowPinnedZoneThroughSpringClockChange()
    {
        var scheduler = Open();
        _clock.Advance(TimeSpan.FromDays(86));
        var job = scheduler.Create(new("Local", "Check", "0 9 * * *", "Europe/Warsaw", CatchUp: false));
        Assert.Equal(DateTimeOffset.Parse("2026-03-28T08:00:00Z"), job.NextRunAt);
        _clock.Advance(TimeSpan.FromDays(2) + TimeSpan.FromHours(10));
        Assert.Equal(0, await scheduler.TickAsync(Token));
        Assert.Equal(3, Assert.Single(scheduler.History(job.Id)).MissedCount);
        Assert.Equal(DateTimeOffset.Parse("2026-03-31T07:00:00Z"), scheduler.Get(job.Id)!.NextRunAt);
    }

    [Fact]
    public async Task StoreRecoveryExtendsGraceForCoveredOneShotsOnly()
    {
        var scheduler = Open();
        var expired = scheduler.Create(new("Expired", "Check", "in 1m"));
        var covered = scheduler.Create(new("Covered", "Check", "in 8m", CatchUp: false));
        var later = scheduler.Create(new("Later", "Check", "in 20m"));
        _clock.Advance(TimeSpan.FromMinutes(5));
        var offline = Database + ".offline";
        File.Move(Database, offline);
        try
        {
            await Assert.ThrowsAsync<SqliteException>(() => scheduler.TickAsync(Token));
            Assert.NotNull(scheduler.LastTickError);
            Assert.False(File.Exists(Database));
            _clock.Advance(TimeSpan.FromMinutes(10));
        }
        finally
        {
            File.Move(offline, Database);
        }
        Assert.Equal(1, await scheduler.TickAsync(Token));
        Assert.Null(scheduler.LastTickError);
        Assert.Equal(RoutineRunStatus.Missed, scheduler.Get(expired.Id)!.LastStatus);
        Assert.Equal(RoutineRunStatus.Succeeded, scheduler.Get(covered.Id)!.LastStatus);
        Assert.Equal(covered.NextRunAt, Assert.Single(scheduler.History(covered.Id)).ScheduledAt);
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(0, await scheduler.TickAsync(Token));
        Assert.Equal(RoutineRunStatus.Missed, scheduler.Get(later.Id)!.LastStatus);
        Assert.Equal(0, await Open().TickAsync(Token));
    }

    [Fact]
    public async Task LegacyDraftWithoutJitterRetainsItsNextSlotAndLedger()
    {
        var scheduler = Open();
        var job = scheduler.Create(new("Earlier", "Check", "1h", Repeat: 2, CatchUp: false));
        var testRun = await scheduler.RunNowAsync(job.Id, Token);
        Sql("""
            PRAGMA application_id = 0;
            PRAGMA user_version = 0;
            UPDATE routines SET draft = json_remove(draft, '$.JitterSeconds');
            """);
        var reopened = Open();
        Assert.Equal(scheduler.Get(job.Id), reopened.Get(job.Id));
        Assert.Equal(testRun, Assert.Single(reopened.History(job.Id)));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await reopened.TickAsync(Token));
        Assert.Equal(1, reopened.Get(job.Id)!.RunCount);
        Assert.Equal(_clock.Start.AddHours(2), reopened.Get(job.Id)!.NextRunAt);
    }

    [Theory]
    [InlineData("0 1 * * *", -1)]
    [InlineData("0 1 * * *", 3601)]
    [InlineData("every 1h", 1)]
    [InlineData("in 1h", 1)]
    public void RejectsInvalidJitterBeforeSaving(string schedule, int seconds)
    {
        var scheduler = Open();
        Assert.Throws<ArgumentException>(() => scheduler.Create(new("Bad", "Check", schedule, JitterSeconds: seconds)));
        Assert.Empty(scheduler.List());
    }

    [Fact]
    public async Task DelayedStartsAreStableAcrossHostsAndInsideGrace()
    {
        var scheduler = Open();
        var job = scheduler.Create(new("Delayed", "Check", "0 1 * * *", GraceMinutes: 0, JitterSeconds: 3600));
        // A fixed job and slot make the 47 second offset reproducible. The two
        // minute grace floor caps a requested hour of spreading to one minute.
        const string id = "00000000000000000000000000000001";
        Sql($"UPDATE routines SET id = '{id}';");
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, await scheduler.TickAsync(Token));
        var restarted = Open();
        Assert.Equal(job.NextRunAt, restarted.Get(id)!.NextRunAt);
        _clock.Advance(TimeSpan.FromSeconds(46));
        Assert.Equal(0, await restarted.TickAsync(Token));
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await scheduler.TickAsync(Token));
        Assert.Equal(0, await restarted.TickAsync(Token));
        var run = Assert.Single(restarted.History(id));
        Assert.Equal(job.NextRunAt, run.ScheduledAt);
        Assert.Equal(job.NextRunAt!.Value.AddSeconds(47), run.StartedAt);
        Assert.Equal(job.NextRunAt.Value.AddDays(1), restarted.Get(id)!.NextRunAt);
    }

    [Fact]
    public async Task ImmediateJobCanStartBehindFourDelayedJobsAndManualRunBypassesDelay()
    {
        var fired = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Open((job, _) =>
        {
            fired.TrySetResult(job.Name);
            return Task.FromResult("OK");
        });
        for (int i = 0; i < 4; i++)
            scheduler.Create(new("Delayed", "Check", "0 1 * * *", JitterSeconds: 3600));
        Sql("UPDATE routines SET id = printf('%032d', rowid);");
        scheduler.Create(new("Immediate", "Check", "0 1 * * *"));
        _clock.Advance(TimeSpan.FromHours(1));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var loop = scheduler.RunAsync(lifetime.Token);
        try
        {
            Assert.Equal("Immediate", await fired.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
        }
        finally
        {
            await lifetime.CancelAsync();
            await loop.WaitAsync(TimeSpan.FromSeconds(5), Token);
        }
        var delayed = scheduler.Get("00000000000000000000000000000001")!;
        var manual = await scheduler.RunNowAsync(delayed.Id, Token);
        Assert.Equal(delayed.NextRunAt, manual.ScheduledAt);
        Assert.Equal(1, scheduler.Get(delayed.Id)!.RunCount);
        Assert.Equal(0, await scheduler.TickAsync(Token));
    }

    private void Sql(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
