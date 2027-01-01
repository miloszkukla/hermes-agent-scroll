namespace Hermes.Routines.Tests;

public sealed partial class RoutineSchedulerTests
{
    private RoutineScheduler WithAdmission(Func<bool> admit, Func<Routine, CancellationToken, Task<string>>? callback = null) =>
        new(Database, callback ?? ((job, _) => Task.FromResult(job.Prompt)), _clock) { CanStartRun = admit };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeniedManualRunsLeaveFutureAndDueSlotsAndBudgetsIntact(bool due)
    {
        bool enabled = false;
        int calls = 0;
        var scheduler = WithAdmission(() => enabled, (job, _) =>
        {
            calls++;
            return Task.FromResult(job.Prompt);
        });
        var job = scheduler.Create(new("Manual", "Prompt", "every 1h", Repeat: 1));
        if (due) _clock.Advance(TimeSpan.FromHours(1));
        var error = await Assert.ThrowsAsync<RoutinePausedException>(() =>
            scheduler.RunNowAsync(job.Id, Token, extraPrompt: "Transient", expected: job.Draft));
        Assert.Contains("paused", error.Message);
        Assert.Equal(0, calls);
        Assert.Equal(job, Open().Get(job.Id));
        Assert.Empty(scheduler.History(job.Id));
        Assert.Empty(scheduler.Inbox());
        Assert.Empty(_home.GetFiles("*.lock"));

        enabled = true;
        var run = await scheduler.RunNowAsync(job.Id, Token);
        Assert.True(run.Manual);
        Assert.Equal("Prompt", run.Output);
        Assert.Equal(1, calls);
        Assert.Equal(due ? job.NextRunAt : null, run.ScheduledAt);
        Assert.Equal(due ? 1 : 0, scheduler.Get(job.Id)!.RunCount);
        Assert.Equal(due, scheduler.Get(job.Id)!.Completed);
    }

    [Theory]
    [InlineData("every 10m", false, 0, 6)]
    [InlineData("every 10m", true, 1, 5)]
    [InlineData("in 10m", null, 0, 1)]
    [InlineData("in 10m", true, 1, 0)]
    public async Task PausedTicksNeitherAdvanceTheSlotNorCountMissesUntilAdmission(
        string schedule, bool? catchUp, int runs, int missed)
    {
        bool enabled = false;
        var scheduler = WithAdmission(() => enabled);
        var job = scheduler.Create(new("Timed", "Prompt", schedule, Repeat: 1, CatchUp: catchUp));
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(0, await scheduler.TickAsync(Token));
        _clock.Advance(TimeSpan.FromMinutes(50));
        Assert.Equal(0, await scheduler.TickAsync(Token));
        Assert.Null(scheduler.LastTickError);
        Assert.Empty(scheduler.Inbox());
        Assert.Empty(scheduler.History(job.Id));
        Assert.Equal(job, Open().Get(job.Id));

        enabled = true;
        Assert.Equal(runs, await scheduler.TickAsync(Token));
        Assert.Equal(missed, scheduler.History(job.Id).Sum(run => run.MissedCount));
        Assert.Equal(runs, scheduler.Get(job.Id)!.RunCount);
        Assert.Equal(0, await scheduler.TickAsync(Token));
    }

    [Fact]
    public async Task EachCandidateNeedsAdmissionWhileAcceptedWorkCanFinish()
    {
        int first = 1;
        bool resumed = false;
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = WithAdmission(() => Volatile.Read(ref resumed) || Interlocked.Exchange(ref first, 0) == 1,
            async (job, token) =>
            {
                started.TrySetResult(job.Id);
                await finish.Task.WaitAsync(token);
                return "Complete";
            });
        var jobs = Enumerable.Range(0, 6).Select(i => scheduler.Create(new($"Job {i}", "Prompt", "in 10m"))).ToArray();
        _clock.Advance(TimeSpan.FromMinutes(10));
        var tick = scheduler.TickAsync(Token);
        string accepted;
        try
        {
            accepted = await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.True(Open().Get(accepted)!.Running);
            var other = jobs.First(job => job.Id != accepted);
            await Assert.ThrowsAsync<RoutinePausedException>(() => scheduler.RunNowAsync(other.Id, Token));
            Assert.Equal(other, scheduler.Get(other.Id));
        }
        finally
        {
            finish.TrySetResult();
        }
        Assert.Equal(1, await tick.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.Equal(RoutineRunStatus.Succeeded, Assert.Single(scheduler.History(accepted)).Status);
        Assert.Equal(1, scheduler.List().Sum(job => job.RunCount));
        Volatile.Write(ref resumed, true);
        Assert.Equal(jobs.Length - 1, await scheduler.TickAsync(Token));
        Assert.All(jobs, job => Assert.Equal("Complete", Assert.Single(scheduler.History(job.Id)).Output));
    }

    [Fact]
    public async Task CancellationDuringAdmissionWinsBeforeAnyClaim()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var scheduler = WithAdmission(() =>
        {
            lifetime.Cancel();
            return true;
        });
        var job = scheduler.Create(new("Cancel", "Prompt", "in 1h"));
        _clock.Advance(TimeSpan.FromHours(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scheduler.RunNowAsync(job.Id, lifetime.Token));
        Assert.Empty(scheduler.History(job.Id));
        Assert.Equal(job, scheduler.Get(job.Id));
        Assert.Empty(_home.GetFiles("*.lock"));
    }

    [Fact]
    public async Task BackgroundLoopCanResumeAndAnExplicitStopStillWorksDuringPause()
    {
        bool enabled = false;
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = WithAdmission(() =>
        {
            if (Volatile.Read(ref enabled)) return true;
            refused.TrySetResult();
            return false;
        }, async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return "";
        });
        var job = scheduler.Create(new("Timer", "Prompt", "every 1h"));
        _clock.Advance(TimeSpan.FromHours(1));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var loop = scheduler.RunAsync(lifetime.Token);
        try
        {
            await refused.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Empty(scheduler.History(job.Id));
            Assert.Equal(job, scheduler.Get(job.Id));
            Volatile.Write(ref enabled, true);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Volatile.Write(ref enabled, false);
            Assert.True(scheduler.Get(job.Id)!.Running);
            Assert.True(scheduler.Cancel(job.Id));
        }
        finally
        {
            await lifetime.CancelAsync();
            await loop.WaitAsync(TimeSpan.FromSeconds(10), Token);
        }
        Assert.Equal(RoutineRunStatus.Cancelled, Assert.Single(scheduler.History(job.Id)).Status);
        Assert.False(scheduler.Get(job.Id)!.Paused);
    }

    [Fact]
    public async Task PausedSchedulerCanStillRecoverAnOrphanWithoutStartingAnything()
    {
        var scheduler = WithAdmission(() => false);
        var job = scheduler.Create(new("Orphan", "Prompt", "every 1h"));
        var due = scheduler.Create(new("Due", "Prompt", "in 1h"));
        _clock.Advance(TimeSpan.FromHours(1));
        Sql($"""
            INSERT INTO routine_runs (id, routine_id, scheduled_at, started_at, status, manual, missed_count)
            VALUES ('{Guid.NewGuid():N}', '{job.Id}', {_clock.Start.UtcTicks}, {_clock.Start.UtcTicks}, 'Running', 0, 0)
            """);
        Assert.Equal(0, await scheduler.TickAsync(Token));
        Assert.Equal(RoutineRunStatus.Interrupted, Assert.Single(scheduler.History(job.Id)).Status);
        Assert.True(scheduler.Get(job.Id)!.Paused);
        Assert.Equal(due, scheduler.Get(due.Id));
        Assert.Empty(scheduler.History(due.Id));
    }
}
