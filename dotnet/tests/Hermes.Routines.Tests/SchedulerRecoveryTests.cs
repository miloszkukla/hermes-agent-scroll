namespace Hermes.Routines.Tests;

public sealed partial class RoutineSchedulerTests
{
    [Theory]
    [InlineData("$.TimeZone", "Obsolete/Zone", 0)]
    [InlineData("$.TimeZone", "Obsolete/Zone", 900)]
    [InlineData("$.Schedule", "obsolete expression", 0)]
    [InlineData("$.Schedule", "0 0 31 2 *", 900)]
    public async Task InvalidSchedulePausesOnceWithoutSpendingARepeatOrBlockingOtherJobs(string field, string value, int jitter)
    {
        List<string> called = [];
        var first = Open((job, _) =>
        {
            lock (called) called.Add(job.Name);
            return Task.FromResult("OK");
        });
        var broken = first.Create(new("Broken", "Private task", "0 1 * * *", "UTC", Repeat: 1, JitterSeconds: jitter));
        Sql($"UPDATE routines SET draft = json_set(draft, '{field}', '{value}')");
        var valid = first.Create(new("Valid", "Work", "every 1h"));
        var second = Open();
        _clock.Advance(TimeSpan.FromHours(1));
        var counts = await Task.WhenAll(first.TickAsync(Token), second.TickAsync(Token));
        Assert.Equal(1, counts.Sum());
        Assert.DoesNotContain("Broken", called);
        Assert.Equal(RoutineRunStatus.Succeeded, second.Get(valid.Id)!.LastStatus);
        var paused = second.Get(broken.Id)!;
        Assert.True(paused.Paused);
        Assert.Equal(0, paused.RunCount);
        Assert.Equal(broken.NextRunAt, paused.NextRunAt);
        var failure = Assert.Single(second.History(broken.Id));
        Assert.Equal(RoutineRunStatus.Failed, failure.Status);
        Assert.DoesNotContain("Private task", failure.Error!);
        Assert.DoesNotContain(value, failure.Error!);
        Assert.Equal(failure, second.GetInboxItem(failure.Id));
        Assert.Equal(0, await first.TickAsync(Token));
        Assert.Single(first.History(broken.Id));

        var repaired = first.Update(broken.Id, broken.Draft with { Schedule = "every 10m", JitterSeconds = null });
        Assert.False(repaired.Paused);
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, await first.TickAsync(Token));
        Assert.True(second.Get(broken.Id)!.Completed);
        Assert.Equal(1, called.Count(name => name == "Broken"));
    }

    [Theory]
    [InlineData("'[corrupt'")]
    [InlineData("json_set(draft, '$.Prompt', null)")]
    [InlineData("json_set(draft, '$.Repeat', 'bad-count')")]
    public async Task UnreadableDefinitionsDegradeHealthWithoutChangingThemOrSkippingOtherWork(string expression)
    {
        var scheduler = Open();
        var damaged = scheduler.Create(new("Damaged", "Do not send", "every 1h"));
        Sql($"UPDATE routines SET draft = {expression}");
        var valid = scheduler.Create(new("Valid", "Check", "every 1h"));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await scheduler.TickAsync(Token));
        Assert.NotNull(scheduler.LastTickError);
        Assert.Empty(scheduler.History(damaged.Id));
        Assert.Equal(RoutineRunStatus.Succeeded, scheduler.Get(valid.Id)!.LastStatus);
        Assert.Equal(0, await scheduler.TickAsync(Token));
        Assert.NotNull(scheduler.LastTickError);
        Sql($"DELETE FROM routines WHERE id = '{damaged.Id}'");
        Assert.Equal(0, await scheduler.TickAsync(Token));
        Assert.Null(scheduler.LastTickError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransientLossOfStoreAfterCallbackDoesNotRepeatWorkOrDiscardResult(bool cancel)
    {
        var calls = 0;
        var retries = 0;
        var offline = Database + ".offline";
        string id = "";
        var clock = new RetryClock(_clock, () =>
        {
            retries++;
            Assert.False(File.Exists(Database));
            File.Move(offline, Database);
            var observer = Open();
            Assert.True(observer.Get(id)!.Running);
            if (cancel) Assert.True(observer.Cancel(id));
        });
        var worker = new RoutineScheduler(Database, (_, context, _) =>
        {
            calls++;
            context.LinkSession(Chat);
            File.Move(Database, offline);
            return Task.FromResult("Complete");
        }, clock);
        var job = worker.Create(new("Briefing", "Check", "every 1h", Repeat: 2));
        id = job.Id;
        _clock.Advance(TimeSpan.FromHours(1));
        var run = await worker.RunNowAsync(job.Id, Token);
        Assert.Equal(1, retries);
        var controller = Open();
        Assert.Equal(cancel ? RoutineRunStatus.Cancelled : RoutineRunStatus.Succeeded, run.Status);
        Assert.Equal(cancel ? null : "Complete", run.Output);
        Assert.Equal(Chat, run.SessionId);
        Assert.Equal(run, Assert.Single(controller.Inbox()));
        Assert.False(controller.Get(job.Id)!.Paused);
        Assert.Equal(1, controller.Get(job.Id)!.RunCount);
        Assert.Equal(0, await controller.TickAsync(Token));
        Assert.Equal(1, calls);
    }

    // Restore the database after the first failed transaction and before its
    // retry starts, regardless of how quickly the test machine schedules work.
    private sealed class RetryClock(TimeProvider clock, Action restore) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            restore();
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }
}
