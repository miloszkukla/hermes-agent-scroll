using Microsoft.Data.Sqlite;

namespace Hermes.Routines.Tests;

public sealed partial class RoutineSchedulerTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-routines-");
    private readonly TestClock _clock = new();
    private string Database => Path.Combine(_home.FullName, "routines.db");

    private RoutineScheduler Open(Func<Routine, CancellationToken, Task<string>>? callback = null) =>
        new(Database, callback ?? ((job, _) => Task.FromResult(job.Prompt)), _clock);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _home.Delete(true);

    [Fact]
    public async Task PersistsRoutineAndResultAcrossRestarts()
    {
        var first = Open();
        var job = first.Create(new RoutineDraft("Briefing", "Write a summary.", "weekdays at 9am", "Europe/Warsaw",
            Workspace: _home.FullName));
        var slot = _clock.Start.AddHours(8);
        Assert.Equal(slot, job.NextRunAt);
        Assert.Equal(0, await first.TickAsync(Token));
        _clock.Advance(TimeSpan.FromHours(8));

        var next = Open();
        Assert.Equal(job, next.Get(job.Id));
        Assert.Equal(1, await next.TickAsync(Token));
        var reopened = Open();
        var updated = Assert.Single(reopened.List());
        Assert.Equal(1, updated.RunCount);
        Assert.Equal(RoutineRunStatus.Succeeded, updated.LastStatus);
        Assert.Equal(slot.AddDays(1), updated.NextRunAt);
        var run = Assert.Single(reopened.History(job.Id));
        Assert.Equal(slot, run.ScheduledAt);
        Assert.Equal(slot, run.StartedAt);
        Assert.Equal(slot, run.FinishedAt);
        Assert.Equal("Write a summary.", run.Output);
        Assert.False(run.Manual);

        Assert.True(reopened.Delete(job.Id));
        Assert.Empty(first.List());
        Assert.Empty(next.History(job.Id));
        Assert.False(next.Delete(job.Id));
    }

    [Fact]
    public void ProfileDatabasesAreIndependentAndPrivate()
    {
        var first = Open();
        first.Create(new("A", "A", "1h"));
        var second = new RoutineScheduler(Path.Combine(_home.FullName, "b", "routines.db"), (_, _) => Task.FromResult("B"));
        Assert.Empty(second.List());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Database));
    }

    [Fact]
    public void RefusesToModifyAnUnrelatedDatabase()
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "CREATE TABLE unrelated(id INTEGER PRIMARY KEY)";
        query.ExecuteNonQuery();
        Assert.Throws<InvalidDataException>(() => Open());
        query.CommandText = "SELECT group_concat(name) FROM sqlite_schema WHERE type='table'";
        Assert.Equal("unrelated", query.ExecuteScalar());
        query.CommandText = "PRAGMA application_id";
        Assert.Equal(0L, query.ExecuteScalar());
    }

    [Fact]
    public void RefusesToExposeAnotherStoreThroughASymbolicLink()
    {
        if (OperatingSystem.IsWindows()) return;
        var target = Path.Combine(_home.FullName, "private.db");
        var other = new RoutineScheduler(target, (_, _) => Task.FromResult("OK"));
        var job = other.Create(new("Private", "Private", "1h"));
        File.CreateSymbolicLink(Database, target);
        Assert.Throws<IOException>(() => Open());
        Assert.Equal(job, Assert.Single(other.List()));
    }

    [Fact]
    public async Task NameAndPromptChangesDoNotMoveARelativeOneShot()
    {
        var scheduler = Open();
        var job = scheduler.Create(new("", "Initial", "in 30m"));
        Assert.Equal("Initial", job.Name);
        _clock.Advance(TimeSpan.FromMinutes(10));
        var edit = scheduler.Update(job.Id, job.Draft with { Name = "Renamed", Prompt = "Edited" });
        Assert.Equal(job.NextRunAt, edit.NextRunAt);
        _clock.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(1, await scheduler.TickAsync(Token));
        Assert.Equal("Edited", Assert.Single(scheduler.History(job.Id)).Output);
        Assert.True(scheduler.Get(job.Id)!.Completed);
        Assert.Throws<InvalidOperationException>(() => scheduler.Resume(job.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => scheduler.RunNowAsync(job.Id, Token));
        var rearmed = scheduler.Update(job.Id, edit.Draft with { Schedule = "in 2h" });
        Assert.Equal(_clock.GetUtcNow().AddHours(2), rearmed.NextRunAt);
        Assert.Equal(0, rearmed.RunCount);
        Assert.False(rearmed.Completed);
    }

    [Theory]
    [InlineData("in 30m")]
    [InlineData("30m")]
    public async Task ManualRunPreservesFutureOccurrenceAndRepeatBudget(string schedule)
    {
        var scheduler = Open();
        var job = scheduler.Create(new("Build", "Check build", schedule, Repeat: 1));
        var manual = await scheduler.RunNowAsync(job.Id, Token);
        Assert.True(manual.Manual);
        Assert.Null(manual.ScheduledAt);
        var tested = scheduler.Get(job.Id)!;
        Assert.Equal(job.NextRunAt, tested.NextRunAt);
        Assert.Equal(0, tested.RunCount);

        _clock.Advance(TimeSpan.FromMinutes(30));
        var due = await scheduler.RunNowAsync(job.Id, Token);
        Assert.Equal(job.NextRunAt, due.ScheduledAt);
        Assert.Equal(0, await scheduler.TickAsync(Token));
        var finished = scheduler.Get(job.Id)!;
        Assert.Equal(1, finished.RunCount);
        Assert.Null(finished.NextRunAt);
        Assert.True(finished.Completed);
        Assert.Equal([due, manual], scheduler.History(job.Id));
    }

    [Fact]
    public async Task IntervalsReanchorOnCompletionAndStopAfterScheduledCount()
    {
        var scheduler = Open((_, _) =>
        {
            _clock.Advance(TimeSpan.FromMinutes(5));
            return Task.FromResult("OK");
        });
        var job = scheduler.Create(new("Report", "Report", "every 2h", Repeat: 2));
        _clock.Advance(TimeSpan.FromHours(2));
        await scheduler.TickAsync(Token);
        var after = scheduler.Get(job.Id)!;
        Assert.Equal(_clock.Start.AddHours(4).AddMinutes(5), after.NextRunAt);
        _clock.Advance(TimeSpan.FromHours(2));
        await scheduler.TickAsync(Token);
        Assert.True(scheduler.Get(job.Id)!.Completed);
        _clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal(0, await scheduler.TickAsync(Token));
        Assert.Equal(2, scheduler.History(job.Id).Count);
    }

    [Fact]
    public async Task PausedJobsNeverRunAndResumeAccountsForMissedSlots()
    {
        var scheduler = Open();
        var job = scheduler.Create(new("News", "Today's news", "every hour", Paused: true));
        _clock.Advance(TimeSpan.FromHours(5));
        Assert.Equal(0, await scheduler.TickAsync(Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => scheduler.RunNowAsync(job.Id, Token));
        Assert.Empty(scheduler.History(job.Id));

        var resumed = scheduler.Resume(job.Id);
        Assert.Equal(job.NextRunAt, resumed.NextRunAt);
        Assert.False(resumed.Paused);
        Assert.Equal(1, await scheduler.TickAsync(Token));
        var history = scheduler.History(job.Id);
        Assert.Equal(RoutineRunStatus.Succeeded, history[0].Status);
        Assert.Equal(RoutineRunStatus.Missed, history[1].Status);
        Assert.Equal(4, history[1].MissedCount);
        Assert.Equal(_clock.Start.AddHours(6), scheduler.Get(job.Id)!.NextRunAt);
        Assert.True(scheduler.Pause(job.Id).Paused);
    }

    [Theory]
    [InlineData("in 10m", null, 0, 1)]
    [InlineData("in 10m", true, 1, 0)]
    [InlineData("every 10m", false, 0, 6)]
    [InlineData("every 10m", true, 1, 5)]
    [InlineData("every 10m", null, 1, 5)]
    public async Task MissedOccurrencesRespectCatchUpPolicy(string schedule, bool? catchUp, int runs, int missed)
    {
        var scheduler = Open();
        var job = scheduler.Create(new("News", "Summarize", schedule, CatchUp: catchUp));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(runs, await scheduler.TickAsync(Token));
        Assert.Equal(missed, scheduler.History(job.Id).Sum(r => r.MissedCount));
        Assert.Equal(0, await scheduler.TickAsync(Token));
        Assert.Equal(schedule.StartsWith("in ", StringComparison.Ordinal), scheduler.Get(job.Id)!.Completed);
    }

    [Theory]
    [InlineData(0, 120, null, 1)]
    [InlineData(0, 121, null, 0)]
    [InlineData(0, 121, true, 1)]
    [InlineData(60, 3500, null, 1)]
    [InlineData(60, 3700, null, 0)]
    public async Task GraceOverridesOnlyPastTheTickTolerance(int grace, int secondsLate, bool? catchUp, int runs)
    {
        var scheduler = Open();
        scheduler.Create(new("Digest", "Digest", "0 1 * * *", "UTC", GraceMinutes: grace, CatchUp: catchUp));
        _clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(secondsLate));
        Assert.Equal(runs, await scheduler.TickAsync(Token));
    }

    [Fact]
    public async Task FailuresAreRecordedAndSecretsRedacted()
    {
        const string secret = "sk-abcdefghijklmnopqrstuvwxyz";
        var scheduler = Open((_, _) => throw new InvalidOperationException($"Provider failed with {secret}."));
        var job = scheduler.Create(new("Check", "Check", "1h"));
        var run = await scheduler.RunNowAsync(job.Id, Token);
        Assert.Equal(RoutineRunStatus.Failed, run.Status);
        Assert.Contains("Provider failed", run.Error);
        Assert.DoesNotContain(secret, run.Error);
        Assert.Equal(run.Error, scheduler.Get(job.Id)!.LastError);
        var complete = await Open((_, _) => Task.FromResult(secret)).RunNowAsync(job.Id, Token);
        Assert.DoesNotContain(secret, complete.Output);
        Assert.Null(scheduler.Get(job.Id)!.LastError);
    }

    [Fact]
    public async Task SimultaneousClientsClaimExactlyOneOccurrenceAndKeepTheOwnerAlive()
    {
        var calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Callback(Routine _, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await finish.Task.WaitAsync(ct);
            return "OK";
        }

        var app = Open(Callback);
        var cli = Open(Callback);
        var job = app.Create(new("Summarize", "Summarize", "30m"));
        _clock.Advance(TimeSpan.FromMinutes(30));
        var first = app.TickAsync(Token);
        var second = cli.TickAsync(Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.True(Open().Get(job.Id)!.Running);
            Assert.True(Open().Get(job.Id)!.Running);
            await Assert.ThrowsAsync<InvalidOperationException>(() => cli.RunNowAsync(job.Id, Token));
            Assert.Throws<InvalidOperationException>(() => app.Delete(job.Id));
            Assert.Throws<InvalidOperationException>(() => cli.Update(job.Id, job.Draft));
            _clock.Advance(TimeSpan.FromDays(7));
            Assert.Equal(0, await Open().TickAsync(Token));
            Assert.True(cli.Pause(job.Id).Paused);
        }
        finally
        {
            finish.TrySetResult();
        }
        Assert.Equal(1, await first + await second);
        Assert.Equal(1, calls);
        Assert.Equal(RoutineRunStatus.Succeeded, Assert.Single(cli.History(job.Id)).Status);
        Assert.True(app.Get(job.Id)!.Paused);
        Assert.Empty(_home.GetFiles("*.lock"));
    }

    [Fact]
    public async Task AcknowledgedCancellationWinsOverSimultaneousShutdown()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = Open(async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return "";
        });
        var job = app.Create(new("Check", "Check", "every 1h"));
        _clock.Advance(TimeSpan.FromHours(1));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var loop = app.RunAsync(lifetime.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.True(Open().Cancel(job.Id));
        await lifetime.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(RoutineRunStatus.Cancelled, Assert.Single(Open().History(job.Id)).Status);
        Assert.False(app.Get(job.Id)!.Paused);
    }

    [Fact]
    public async Task CancellationTargetsOnlyTheInFlightAttemptEvenAcrossInstances()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = Open(async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(TimeSpan.FromSeconds(20), ct);
            return "late";
        });
        var cli = Open();
        var job = app.Create(new("Check", "Check", "1h"));
        var run = app.RunNowAsync(job.Id, Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.True(cli.Cancel(job.Id));
        var cancelled = await run.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(RoutineRunStatus.Cancelled, cancelled.Status);
        Assert.False(app.Cancel(job.Id));
        Assert.Equal(job.NextRunAt, cli.Get(job.Id)!.NextRunAt);
        Assert.Equal(RoutineRunStatus.Succeeded, (await cli.RunNowAsync(job.Id, Token)).Status);
    }

    [Fact]
    public async Task BackgroundLoopAdmitsOtherJobsAndDrainsActiveAttemptsOnShutdown()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Open(async (job, ct) =>
        {
            if (job.Name == "First")
            {
                started.SetResult();
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
            }
            else
                second.SetResult();
            return "OK";
        });
        var first = scheduler.Create(new("First", "Wait", "every 1h"));
        _clock.Advance(TimeSpan.FromHours(1));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var loop = scheduler.RunAsync(lifetime.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            scheduler.Create(new("Second", "Now", _clock.GetUtcNow().ToString("O")));
            await second.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.True(scheduler.Get(first.Id)!.Running);
        }
        finally
        {
            await lifetime.CancelAsync();
            await loop.WaitAsync(TimeSpan.FromSeconds(10), Token);
        }
        Assert.Equal(RoutineRunStatus.Interrupted, Assert.Single(scheduler.History(first.Id)).Status);
        Assert.True(scheduler.Get(first.Id)!.Paused);
        Assert.Empty(_home.GetFiles("*.lock"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartMarksUnownedAttemptsWithoutReplayingThem(bool manual)
    {
        var job = Open().Create(new("Check", "Check", "1h"));
        // Simulate process death after the ledger commit, before saving a result.
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                INSERT INTO routine_runs (id, routine_id, scheduled_at, started_at, status, manual, missed_count)
                VALUES ($run, $job, $due, $now, 'Running', $manual, 0)
                """;
            command.Parameters.AddWithValue("$run", Guid.NewGuid().ToString("N"));
            command.Parameters.AddWithValue("$job", job.Id);
            command.Parameters.AddWithValue("$due", manual ? DBNull.Value : _clock.Start.UtcTicks);
            command.Parameters.AddWithValue("$now", _clock.Start.UtcTicks);
            command.Parameters.AddWithValue("$manual", manual);
            command.ExecuteNonQuery();
        }

        var restarted = Open();
        var recovered = Assert.Single(restarted.History(job.Id));
        Assert.Equal(RoutineRunStatus.Interrupted, recovered.Status);
        Assert.False(restarted.Get(job.Id)!.Running);
        Assert.Equal(!manual, restarted.Get(job.Id)!.Paused);
        Assert.Equal(0, await Open().TickAsync(Token));
        Assert.Equal(recovered, Assert.Single(restarted.History(job.Id)));
    }

    [Theory]
    [InlineData("", "every 2h", null)]
    [InlineData("OK", "every 2h", 5)]
    [InlineData("OK", "weekly", null)]
    [InlineData("OK", "2030-07-07T12:15:00Z", 5)]
    [InlineData("OK", "2020-07-07T12:15:00Z", null)]
    [InlineData("OK", "0 9 * * *", 1441)]
    public void MalformedDefinitionsDoNotChangeTheStore(string prompt, string schedule, int? grace)
    {
        var scheduler = Open();
        var first = scheduler.Create(new("Initial", "OK", "2h"));
        var invalid = new RoutineDraft("Invalid", prompt, schedule, GraceMinutes: grace);
        Assert.ThrowsAny<ArgumentException>(() => scheduler.Create(invalid));
        Assert.ThrowsAny<ArgumentException>(() => scheduler.Update(first.Id, invalid));
        Assert.Equal(first, Assert.Single(scheduler.List()));
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Start { get; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        private TimeSpan _elapsed;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => Start + _elapsed;
        public void Advance(TimeSpan span) => _elapsed += span;
    }
}
