namespace Hermes.Routines.Tests;

public sealed partial class RoutineSchedulerTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData(" FOREVER ", null)]
    [InlineData("infinite", null)]
    [InlineData("inf", null)]
    [InlineData("none", null)]
    [InlineData("-4", null)]
    [InlineData("0", null)]
    [InlineData("once", 1)]
    [InlineData("ONE", 1)]
    [InlineData("1x", 1)]
    [InlineData(" 03 ", 3)]
    public void NormalizesRepeatAliases(string? value, int? expected) =>
        Assert.Equal(expected, RoutineSchedule.ParseRepeat(value));

    [Theory]
    [InlineData("3.5")]
    [InlineData("banana")]
    [InlineData("2147483648")]
    public void RejectsUnknownRepeatValues(string value) =>
        Assert.Throws<ArgumentException>(() => RoutineSchedule.ParseRepeat(value));

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, 1)]
    public async Task ChangingOneShotToRecurringDistinguishesAutomaticAndExplicitLimit(bool supplied, int? limit)
    {
        var scheduler = Open();
        var job = scheduler.Create(new("Reminder", "Check", "in 1h"));
        Assert.True(job.IsOneShot);
        Assert.DoesNotContain("IsOneShot", System.Text.Json.JsonSerializer.Serialize(job));
        Assert.Equal(1, job.Draft.Repeat);
        var edited = scheduler.Update(job.Id, job.Draft with { Schedule = "every 2h" }, repeatSpecified: supplied);
        Assert.False(edited.IsOneShot);
        Assert.Equal(limit, edited.Draft.Repeat);
        _clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await scheduler.TickAsync(Token));
        Assert.Equal(supplied, Open().Get(job.Id)!.Completed);
    }

    [Fact]
    public async Task ScheduleAndZoneEditsPreserveConsumedRepeats()
    {
        var scheduler = Open();
        var job = scheduler.Create(new("Reminder", "Check", "every 1h", Repeat: 2));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await scheduler.TickAsync(Token));
        var changed = scheduler.Update(job.Id, job.Draft with { Schedule = "0 9 * * *" });
        var zoned = scheduler.Update(job.Id, changed.Draft with { TimeZone = "Europe/Warsaw" });
        Assert.Equal(1, zoned.RunCount);
        Assert.Equal(_clock.Start.AddHours(8), zoned.NextRunAt);
        Assert.Throws<ArgumentException>(() => scheduler.Update(job.Id, zoned.Draft with { Repeat = 1, Schedule = "1h" }));
        Assert.Equal(zoned, Open().Get(job.Id));
        _clock.Advance(TimeSpan.FromHours(7));
        Assert.Equal(1, await scheduler.TickAsync(Token));
        Assert.True(scheduler.Get(job.Id)!.Completed);
        Assert.Equal(2, scheduler.History(job.Id).Count);
    }

    [Fact]
    public async Task RearmSchedulesAFreshOneShotAndPreservesEarlierResults()
    {
        var scheduler = Open();
        var job = scheduler.Create(new("Reminder", "Check", "in 1h"));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await scheduler.TickAsync(Token));
        Assert.Throws<ArgumentException>(() => scheduler.Rearm(job.Id, "every hour"));
        Assert.Throws<ArgumentException>(() => scheduler.Rearm(job.Id, _clock.Start.ToString("O")));
        Assert.True(scheduler.Get(job.Id)!.Completed);

        var rearmed = scheduler.Rearm(job.Id, "in 1h");
        Assert.Equal(_clock.Start.AddHours(2), rearmed.NextRunAt);
        Assert.Equal(0, rearmed.RunCount);
        Assert.False(rearmed.Completed);
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await Open().TickAsync(Token));
        var history = scheduler.History(job.Id);
        Assert.Equal([rearmed.NextRunAt, job.NextRunAt], history.Select(r => r.ScheduledAt));
        Assert.True(scheduler.Get(job.Id)!.Completed);
    }

    [Fact]
    public void ConvertingCronToReminderDropsInheritedCronOnlyOptions()
    {
        var scheduler = Open();
        var job = scheduler.Create(new("Reminder", "Check", "@daily", GraceMinutes: 0, JitterSeconds: 30));
        Assert.Throws<ArgumentException>(() => scheduler.Rearm(job.Id, "in 1h"));
        var changed = scheduler.Update(job.Id, job.Draft with { Schedule = "in 1h" });
        Assert.Null(changed.Draft.GraceMinutes);
        Assert.Null(changed.Draft.JitterSeconds);
        Assert.Equal(1, changed.Draft.Repeat);
    }

    [Fact]
    public async Task StaleDueTimeCannotSpendAnExhaustedRepeatTwice()
    {
        var scheduler = Open();
        var job = scheduler.Create(new("Reminder", "Check", "in 30m"));
        _clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(1, await scheduler.TickAsync(Token));
        Sql($"UPDATE routines SET next_at = {_clock.GetUtcNow().UtcTicks};");
        var recovered = Open();
        Assert.Equal(0, await recovered.TickAsync(Token));
        Assert.True(recovered.Get(job.Id)!.Completed);
        Assert.Single(recovered.History(job.Id));
    }

    [Fact]
    public async Task CancellationAcceptedDuringCompletionWinsAndConsumesOnlyTheDueAttempt()
    {
        var cli = Open();
        var scheduler = Open((job, _) =>
        {
            Assert.True(cli.Cancel(job.Id));
            return Task.FromResult("late reply");
        });
        var job = scheduler.Create(new("Reminder", "Check", "every 1h", Repeat: 2));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await scheduler.TickAsync(Token));
        var cancelled = Assert.Single(cli.History(job.Id));
        Assert.Equal(RoutineRunStatus.Cancelled, cancelled.Status);
        Assert.Null(cancelled.Output);
        Assert.Equal(1, cli.Get(job.Id)!.RunCount);
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await cli.TickAsync(Token));
        Assert.True(cli.Get(job.Id)!.Completed);
        Assert.Equal(RoutineRunStatus.Succeeded, cli.Get(job.Id)!.LastStatus);
    }

    [Fact]
    public async Task ExtraPromptIsVisibleOnlyToTheManualCallback()
    {
        var scheduler = Open();
        var job = scheduler.Create(new("Reminder", "Check", "in 30m"));
        var manual = await scheduler.RunNowAsync(job.Id, Token, "For the demo");
        Assert.StartsWith("Check", manual.Output);
        Assert.EndsWith("For the demo", manual.Output);
        Assert.Equal(job.Draft, Open().Get(job.Id)!.Draft);
        _clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(1, await scheduler.TickAsync(Token));
        Assert.Equal("Check", scheduler.History(job.Id)[0].Output);
    }

    [Fact]
    public async Task FailedDispatchCountsOnceButEarlyManualAttemptDoesNot()
    {
        var scheduler = Open((_, _) => throw new InvalidOperationException("No service"));
        var job = scheduler.Create(new("Reminder", "Check", "every 1h", Repeat: 1));
        Assert.Equal(RoutineRunStatus.Failed, (await scheduler.RunNowAsync(job.Id, Token)).Status);
        Assert.Equal(0, scheduler.Get(job.Id)!.RunCount);
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await scheduler.TickAsync(Token));
        var completed = Open().Get(job.Id)!;
        Assert.True(completed.Completed);
        Assert.Equal(1, completed.RunCount);
        Assert.Equal(RoutineRunStatus.Failed, completed.LastStatus);
    }
}
