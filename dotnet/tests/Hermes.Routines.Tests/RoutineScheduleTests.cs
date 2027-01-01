using System.Globalization;

namespace Hermes.Routines.Tests;

public sealed class RoutineScheduleTests
{
    private static readonly DateTimeOffset Thursday = Utc("2026-01-01 01:00");

    private static DateTimeOffset Utc(string text) =>
        DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    [Theory]
    [InlineData("30m", "2026-01-01 01:30")]
    [InlineData("every 2 hours", "2026-01-01 03:00")]
    [InlineData("in 1d", "2026-01-02 01:00")]
    [InlineData("every hour", "2026-01-01 02:00")]
    [InlineData("every day", "2026-01-02 01:00")]
    [InlineData("weekdays at 9am", "2026-01-01 09:00")]
    [InlineData("weekends at noon", "2026-01-03 12:00")]
    [InlineData("Monday, Wednesday at 9am", "2026-01-05 09:00")]
    [InlineData("every tues and fri at 3:15 pm", "2026-01-02 15:15")]
    [InlineData("every Thursday at 12am", "2026-01-08 00:00")]
    [InlineData("every Monday 12pm", "2026-01-05 12:00")]
    [InlineData("every mon, thu at 14:30", "2026-01-01 14:30")]
    [InlineData("every friday midnight", "2026-01-02 00:00")]
    [InlineData("@hourly", "2026-01-01 02:00")]
    [InlineData("*/15 1-3 * JAN-MAR MON-FRI", "2026-01-01 01:15")]
    [InlineData("0 10 1 * FRI", "2026-01-01 10:00")]
    [InlineData("0 10 25 * FRI", "2026-01-02 10:00")]
    [InlineData("0 10 * * 7", "2026-01-04 10:00")]
    [InlineData("0 10 * * * 25", "2026-01-01 10:00:25")]
    [InlineData("2026-01-02T18:45:00+05:30", "2026-01-02 13:15")]
    [InlineData("2026-01-02T18:45:00Z", "2026-01-02 18:45")]
    [InlineData("2026-01-02", "2026-01-02 00:00")]
    public void NextMatchesHermesSyntax(string schedule, string expected)
    {
        Assert.Equal(Utc(expected), RoutineSchedule.Next(schedule, Thursday, "UTC"));
    }

    [Theory]
    [InlineData("every Monday")]
    [InlineData("Wednesday at 13pm")]
    [InlineData("Thursday at 8:61")]
    [InlineData("every day at 24")]
    [InlineData("every 0m")]
    [InlineData("every -1h")]
    [InlineData("in 5y")]
    [InlineData("in 99999999999999999999999m")]
    [InlineData("")]
    [InlineData(",")]
    [InlineData("2026-02-31T12:15:00")]
    [InlineData("0 12 31 2 *")]
    [InlineData("0 17 * * XXXXX")]
    [InlineData("61 * * * *")]
    public void RejectsUnsupportedAndImpossibleSchedules(string schedule)
    {
        Assert.ThrowsAny<ArgumentException>(() => RoutineSchedule.Next(schedule, Thursday, "UTC"));
    }

    [Fact]
    public void OffsetlessTimeUsesPinnedZone()
    {
        Assert.Equal(Utc("2026-01-02 03:30"), RoutineSchedule.Next("2026-01-02T09:00", Thursday, "Asia/Kolkata"));
        Assert.Equal(Utc("2026-01-02 09:00"), RoutineSchedule.Next("2026-01-02T09:00Z", Thursday, "Asia/Kolkata"));
        Assert.Throws<ArgumentException>(() => RoutineSchedule.Next("30m", Thursday, "Not/AZone"));
    }

    [Theory]
    [InlineData("2026-03-08 06:30", "America/Toronto")]
    [InlineData("2026-11-01 04:30", "America/Toronto")]
    [InlineData("2026-04-04 14:45", "Australia/Lord_Howe")]
    public void DurationsPreserveElapsedTimeAcrossClockChanges(string start, string zone)
    {
        var before = Utc(start);
        Assert.Equal(before.AddHours(2), RoutineSchedule.Next("every 2h", before, zone));
        Assert.Equal(before.AddHours(2), RoutineSchedule.Next("in 2h", before, zone));
    }

    [Fact]
    public void WallClockIsStableForTheEntireYear()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Toronto");
        var at = Thursday;
        for (var i = 0; i < 365; i++)
        {
            var next = RoutineSchedule.Next("0 9 * * *", at, zone.Id);
            Assert.True(next > at);
            Assert.Equal(new TimeSpan(9, 0, 0), TimeZoneInfo.ConvertTime(next, zone).TimeOfDay);
            at = next;
        }
    }

    [Theory]
    [InlineData("*/30 * * * *", 4)]
    [InlineData("0 * * * *", 2)]
    [InlineData("*/15 1 * * *", 8)]
    [InlineData("30 1 * * *", 1)]
    [InlineData("10-50/10 1 * * *", 5)]
    [InlineData("0,15,30,45 1 * * *", 4)]
    [InlineData("@hourly", 2)]
    [InlineData("@daily", 0)]
    public void WildcardsRunBothPassesOfRepeatedHourButFixedSlotsDoNot(string expression, int expected)
    {
        var start = Utc("2026-11-01 05:00");
        var end = Utc("2026-11-01 07:00");
        var previous = start.AddMinutes(-1);
        var count = 0;
        while (true)
        {
            var next = RoutineSchedule.Next(expression, previous, "America/New_York");
            Assert.True(next > previous);
            if (next >= end)
                break;
            count++;
            previous = next;
        }
        Assert.Equal(expected, count);
    }
}
