using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Hermes.Routines.Tests;

public sealed class BlueprintCatalogTests
{
    private static readonly DateTimeOffset Friday = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static BlueprintSpec Fill(string key, string name, string value) =>
        BlueprintCatalog.Fill(key, new Dictionary<string, string> { [name] = value });

    [Fact]
    public void BuiltInKeysAndUnrenderedInstructionsMatchThePinnedCatalog()
    {
        string[] keys =
        [
            "morning-brief", "important-mail", "weekly-review", "workday-start", "custom-reminder",
            "evening-winddown", "news-digest", "bill-renewal-watch", "price-watch", "competitor-watch",
            "habit-checkin", "hydration-move", "meal-plan", "learn-daily", "gratitude-journal", "on-this-day"
        ];
        Assert.Equal(keys, BlueprintCatalog.All.Select(b => b.Key));

        // UTF-8 of NUL-separated key and prompt_template pairs from cron/blueprint_catalog.py at 3adeaf68.
        string source = string.Join('\0', BlueprintCatalog.All.SelectMany(b => new[] { b.Key, b.PromptTemplate }));
        Assert.Equal("1c333cf77df189952acea58a70576a9228ee5d52ee646df134e24e27365aaf81",
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source))));
    }

    [Theory]
    [InlineData("morning-brief", "0 8 * * *")]
    [InlineData("important-mail", "*/30 * * * *", "email-inbox-triage")]
    [InlineData("weekly-review", "0 18 * * 0", "weekly-review-planning")]
    [InlineData("workday-start", "0 9 * * 1-5")]
    [InlineData("custom-reminder", "0 14 * * *")]
    [InlineData("evening-winddown", "0 21 * * *")]
    [InlineData("news-digest", "0 18 * * 1-5")]
    [InlineData("bill-renewal-watch", "0 10 * * *")]
    [InlineData("price-watch", "0 */6 * * *", "product-price-monitor")]
    [InlineData("habit-checkin", "0 20 * * *")]
    [InlineData("hydration-move", "0 9-17/1 * * 1-5")]
    [InlineData("meal-plan", "0 17 * * 0")]
    [InlineData("learn-daily", "30 8 * * 1-5")]
    [InlineData("gratitude-journal", "30 21 * * *")]
    [InlineData("on-this-day", "30 7 * * *")]
    public void DefaultSpecRetainsExactSchedulesAndPrerequisites(string key, string schedule, string? skill = null)
    {
        var spec = Assert.IsType<BlueprintSpec>(BlueprintCatalog.Prefill(key));
        var template = Assert.IsType<AutomationBlueprint>(BlueprintCatalog.Find(key));
        Assert.Equal(schedule, spec.Schedule);
        Assert.Equal(schedule, spec.RoutineSchedule);
        Assert.Equal(key, spec.Key);
        Assert.Equal(template.Title, spec.Name);
        Assert.Equal("origin", spec.Deliver);
        if (skill == null) Assert.Empty(spec.Skills);
        else Assert.Equal(skill, Assert.Single(spec.Skills));
        Assert.All(template.Slots, slot => Assert.Equal(slot.Default, spec.Values[slot.Name]));
        Assert.DoesNotContain("{", spec.Prompt);
        Assert.True(RoutineSchedule.Next(spec.RoutineSchedule, Friday, "UTC") > Friday);
    }

    [Fact]
    public void InvalidSourceDefaultRequiresAnExplicitPresetBeforeUse()
    {
        const string key = "competitor-watch";
        Assert.Null(BlueprintCatalog.Prefill(key));
        var error = Assert.Throws<BlueprintFillException>(() => BlueprintCatalog.Fill(key));
        Assert.Equal("recurrence", error.Slot);
        Assert.Contains("weekdays", error.Message);
        var entry = BlueprintCatalog.CatalogEntry(key);
        Assert.Equal("monday at 09:00", entry.GetProperty("scheduleHuman").GetString());
        Assert.Contains("recurrence=monday", entry.GetProperty("command").GetString());
        var corrected = Fill(key, "recurrence", "weekdays");
        Assert.Equal("0 9 * * 1-5", corrected.Schedule);
        Assert.Equal("competitor-news-monitor", Assert.Single(corrected.Skills));
        Assert.Null(BlueprintCatalog.Prefill(key));
    }

    [Fact]
    public void FallbacksAndQuietInstructionsSurviveFilling()
    {
        var brief = BlueprintCatalog.Fill("morning-brief");
        Assert.Empty(brief.Skills);
        Assert.EndsWith("If no calendar or mail source is connected, give a brief good-morning with the date and weather " +
            "and offer to connect calendar/email.", brief.Prompt);
        Assert.Contains("do not send mail, edit events, or create tasks", brief.Prompt);
        Assert.Contains("If no calendar is connected", BlueprintCatalog.Fill("evening-winddown").Prompt);
        Assert.Contains("[SILENT]", BlueprintCatalog.Fill("important-mail").Prompt);
        Assert.Contains("[SILENT]", BlueprintCatalog.Fill("news-digest").Prompt);
    }

    [Fact]
    public void MetadataKeepsFieldOrderAndOpenDeliverySuggestions()
    {
        foreach (var b in BlueprintCatalog.All)
        {
            var schema = BlueprintCatalog.FormSchema(b.Key);
            var entry = BlueprintCatalog.CatalogEntry(b.Key);
            Assert.InRange(entry.GetRawText().Length, 1, 8192);
            foreach (var property in schema.EnumerateObject())
                Assert.True(JsonElement.DeepEquals(property.Value, entry.GetProperty(property.Name)));
            Assert.Equal("builtin", entry.GetProperty("source").GetString());
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("plugin").ValueKind);
            Assert.Equal(b.ScheduleTemplate, entry.GetProperty("schedule").GetString());
            Assert.Equal(b.ScheduleHuman, entry.GetProperty("scheduleHuman").GetString());
            Assert.Equal(BlueprintCatalog.Command(b.Key), entry.GetProperty("command").GetString());
            Assert.Equal(BlueprintCatalog.DeepLink(b.Key), entry.GetProperty("appUrl").GetString());
            var fields = schema.GetProperty("fields").EnumerateArray().ToArray();
            Assert.Equal(b.Slots.Select(s => s.Name), fields.Select(f => f.GetProperty("name").GetString()));
            var deliver = Assert.Single(fields, f => f.GetProperty("name").GetString() == "deliver");
            Assert.False(deliver.GetProperty("strict").GetBoolean());
            Assert.False(deliver.GetProperty("optional").GetBoolean());
            Assert.Equal("origin", deliver.GetProperty("default").GetString());
            Assert.Equal(["origin", "local", "telegram", "discord", "email"],
                deliver.GetProperty("options").EnumerateArray().Select(v => v.GetString()));
        }
        Assert.Equal("matrix:room", Fill("morning-brief", "deliver", "matrix:room").Deliver);
    }

    [Fact]
    public void UserValuesAreSubstitutedOnceAndFrozenAtReview()
    {
        const string topic = "Énergie {count} {topic} {hour} {{x}} $1 $& ${event} 😁";
        var values = new Dictionary<string, string> { ["topic"] = topic, ["count"] = "8" };
        var spec = BlueprintCatalog.Fill("news-digest", values);
        values["topic"] = "replacement";
        Assert.Equal(topic, spec.Values["topic"]);
        Assert.Contains("about: " + topic + ". Dedupe", spec.Prompt);
        Assert.Contains("at most 8 bullets", spec.Prompt);
        Assert.Equal("0 18 * * 1-5", spec.Schedule);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, string>)spec.Values).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<AutomationBlueprint>)BlueprintCatalog.All).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<BlueprintSlot>)BlueprintCatalog.All[0].Slots).Clear());
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, string>)BlueprintCatalog.WeekdayPresets).Clear());
    }

    [Fact]
    public void CommandAndLinkPreserveQuotesAndEncodeDelimitersAsData()
    {
        const string key = "custom-reminder";
        var values = new Dictionary<string, string> { ["what"] = "A&B + \"café\" \\ {x} #?", ["deliver"] = "local" };
        Assert.Equal("/blueprint custom-reminder what=\"A&B + \\\"café\\\" \\\\ {x} #?\" time=14:00 recurrence=everyday deliver=local",
            BlueprintCatalog.Command(key, values));
        Assert.Equal("hermes://blueprint/custom-reminder?what=A%26B+%2B+%22caf%C3%A9%22+%5C+%7Bx%7D+%23%3F" +
            "&time=14%3A00&recurrence=everyday&deliver=local", BlueprintCatalog.DeepLink(key, values));
        values["time"] = "24:00";
        Assert.Throws<BlueprintFillException>(() => BlueprintCatalog.Command(key, values));
        Assert.Throws<BlueprintFillException>(() => BlueprintCatalog.DeepLink(key, values));
    }

    [Theory]
    [InlineData("0:00", "0 0 * * *")]
    [InlineData(" 00:01 ", "1 0 * * *")]
    [InlineData("7:09", "9 7 * * *")]
    [InlineData("09:10", "10 9 * * *")]
    [InlineData("10:30", "30 10 * * *")]
    [InlineData("23:59", "59 23 * * *")]
    public void ClockTimesBecomeUnpaddedCronFields(string time, string schedule) =>
        Assert.Equal(schedule, Fill("morning-brief", "time", time).Schedule);

    [Theory]
    [InlineData("everyday", "*")]
    [InlineData("WEEKDAYS", "1-5")]
    [InlineData("Weekends", "0,6")]
    public void NamedWeekdaysAreCaseInsensitive(string preset, string expected)
    {
        Assert.Equal(expected, BlueprintCatalog.WeekdayPresets[preset]);
        Assert.Equal("30 8 * * " + expected, Fill("learn-daily", "recurrence", preset).Schedule);
    }

    [Theory]
    [InlineData("sunday", "0")]
    [InlineData("monday", "1")]
    [InlineData("friday", "5")]
    [InlineData("saturday", "6")]
    public void NamedDaysMapToCronSundayZero(string day, string dow) =>
        Assert.Equal("0 18 * * " + dow, Fill("weekly-review", "day", day).Schedule);

    [Theory]
    [InlineData("important-mail", "interval_min", "60", "*/60 * * * *", "0 * * * *", 1)]
    [InlineData("price-watch", "interval_h", "24", "0 */24 * * *", "0 0 * * *", 24)]
    public void WholeFieldStepsKeepTheSourceButRunAtTheNextBoundary(string key, string field, string value,
        string source, string native, int hours)
    {
        var spec = Fill(key, field, value);
        Assert.Equal(source, spec.Schedule);
        Assert.Equal(native, spec.RoutineSchedule);
        Assert.Equal(Friday.AddHours(hours), RoutineSchedule.Next(native, Friday.AddMinutes(58), "UTC"));
    }

    [Fact]
    public void EveryHydrationWindowKeepsItsFirstHourAndSkipsTheWeekend()
    {
        for (int step = 1; step <= 3; step++)
        for (int start = 7; start <= 10; start++)
        for (int end = 16; end <= 19; end++)
        {
            var schedule = BlueprintCatalog.Fill("hydration-move", new Dictionary<string, string>
            {
                ["start_hour"] = start.ToString(CultureInfo.InvariantCulture),
                ["end_hour"] = end.ToString(CultureInfo.InvariantCulture),
                ["interval_hours"] = step.ToString(CultureInfo.InvariantCulture)
            }).RoutineSchedule;
            var at = Friday;
            for (int hour = start; hour <= end; hour += step)
            {
                at = RoutineSchedule.Next(schedule, at, "UTC");
                Assert.Equal(Friday.AddHours(hour), at);
            }
            Assert.Equal(Friday.AddDays(3).AddHours(start), RoutineSchedule.Next(schedule, at, "UTC"));
        }
    }

    [Theory]
    [InlineData("morning-brief", "time", "24:00")]
    [InlineData("morning-brief", "time", "00:60")]
    [InlineData("morning-brief", "time", "10:0")]
    [InlineData("morning-brief", "time", "010:00")]
    [InlineData("morning-brief", "time", "07:30:00")]
    [InlineData("morning-brief", "time", "9:00 AM")]
    [InlineData("morning-brief", "time", "*/5 * * * *")]
    [InlineData("morning-brief", "deliver", "")]
    [InlineData("weekly-review", "day", "tuesday")]
    [InlineData("weekly-review", "day", "MONDAY")]
    [InlineData("custom-reminder", "recurrence", "saturday")]
    [InlineData("custom-reminder", "recurrence", "1-5")]
    [InlineData("custom-reminder", "recurrence", "weekdays ")]
    [InlineData("important-mail", "interval_min", "0")]
    [InlineData("important-mail", "interval_min", "90")]
    [InlineData("important-mail", "interval_min", " 15 ")]
    [InlineData("price-watch", "interval_h", "25")]
    [InlineData("hydration-move", "interval_hours", "0")]
    [InlineData("hydration-move", "start_hour", "17")]
    [InlineData("hydration-move", "end_hour", "23")]
    [InlineData("news-digest", "count", "05")]
    [InlineData("news-digest", "count", "6")]
    [InlineData("meal-plan", "diet", "Vegan")]
    [InlineData("meal-plan", "meals", "anything")]
    [InlineData("meal-plan", "effort", "")]
    [InlineData("on-this-day", "flavor", "{time}")]
    [InlineData("custom-reminder", "what", "   ")]
    [InlineData("custom-reminder", "what", "new\nline")]
    [InlineData("custom-reminder", "what", "end\0")]
    [InlineData("custom-reminder", "what", "a\u202eb")]
    [InlineData("custom-reminder", "what", "a\u2028b")]
    [InlineData("custom-reminder", "what", "a\u2029b")]
    public void BadFieldsNameTheFailingSlot(string key, string name, string value)
    {
        var error = Assert.Throws<BlueprintFillException>(() => Fill(key, name, value));
        Assert.Equal(name, error.Slot);
    }

    [Fact]
    public void LengthLimitAndMalformedUnicodeAreCheckedBeforeRendering()
    {
        var text = new string('a', BlueprintCatalog.MaxFieldLength);
        Assert.Equal(2048, text.Length);
        Assert.Equal("Remind the user: " + text, Fill("custom-reminder", "what", text).Prompt);
        foreach (var bad in new[] { text + 'b', "bad\ud800", null! })
        {
            var error = Assert.Throws<BlueprintFillException>(() => Fill("custom-reminder", "what", bad));
            Assert.Equal("what", error.Slot);
            Assert.InRange(error.Message.Length, 1, 128);
        }
    }

    [Fact]
    public void UnknownTemplatesAndUnknownFieldsNeverSelectTheDefaults()
    {
        Assert.Null(BlueprintCatalog.Find("plugin:morning-brief"));
        Assert.Null(BlueprintCatalog.Prefill("missing"));
        Assert.Throws<BlueprintFillException>(() => BlueprintCatalog.Fill("Morning-Brief"));
        foreach (var name in new[] { "tiem", "TIME", "schedule", "origin" })
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [name] = "09:15" };
            var error = Assert.Throws<BlueprintFillException>(() => BlueprintCatalog.Fill("morning-brief", values));
            Assert.Equal(name, error.Slot);
            Assert.Contains("time, deliver", error.Message);
        }
        var invalid = Assert.Throws<BlueprintFillException>(() => Fill("morning-brief", "password\nprivate", "secret"));
        Assert.Null(invalid.Slot);
        Assert.DoesNotContain("private", invalid.Message);
        Assert.DoesNotContain("secret", invalid.Message);
    }
}
