using System.Text.Json;
using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public void InsightsTrackDailyAndHourlyActivitySeparatelyFromProviderUsage()
    {
        var now = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(16));
        string id = _host.Store.Create("Private subject").Id;
        foreach (int daysAgo in new[] { 9, 8, 7, 6, 1, 0 })
            _host.Store.Append(id, new("user", "Private note", Timestamp: now.AddDays(-daysAgo)));
        _host.Store.Append(id, new("assistant", "Private reply", Timestamp: now.AddHours(1)));
        _host.Store.AddUsage(id, 500, 140, "outside range", timestamp: now.AddDays(-9));
        _host.Store.AddUsage(id, 12, 4, "test-model", 3, now.AddDays(-8));
        _host.Store.AddUsage(id, 18, 8, "test-model", 8, now);
        _host.Store.Archive(id, true);
        var report = _host.Insights(9, "NATIVE", Token);
        Assert.Equal(DateOnly.FromDateTime(now.Date).AddDays(-8), report.From);
        Assert.Equal(DateOnly.FromDateTime(now.Date), report.Through);
        Assert.Equal(5, report.ActiveDays);
        Assert.Equal(3, report.LongestStreak);
        Assert.Equal(2, report.CurrentStreak);
        Assert.Equal(16, report.PeakHour);
        Assert.Equal(5, report.Activity.Hours[16]);
        Assert.Equal(1, report.Activity.Hours[17]);
        Assert.Equal(7, report.Weekdays.Count);
        Assert.Equal(6, report.Weekdays.Sum());
        Assert.Equal(2, report.Requests);
        Assert.Equal(1, report.MeteredSessions);
        Assert.Equal(2, report.Daily.Count);
        Assert.Equal(new TokenUsage(30, 12, 11), report.Totals);
        Assert.Equal("test-model", Assert.Single(report.Models).Model);
        Assert.DoesNotContain("Private", JsonSerializer.Serialize(report));
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public void InsightLabelsExcludeSecretsAndCountsOnlyModeHidesToolSkillAndModelNames()
    {
        const string key = "temporary-fixture-secret";
        _host.ConfigureTemporary(_host.Settings, key);
        string id = _host.Store.Create("Private title").Id;
        _host.Store.AppendBatch(id, [
            new("assistant", "Private body", [
                new("a", "skill_view", """{"name":"weekly-plan","file":"private-path"}"""),
                new("b", "tool-" + key, "{}")
            ], Reasoning: "Private reasoning"),
            new("tool", "Private response", ToolCallId: "a", ToolName: "skill_view"),
            new("tool", "Private error", ToolCallId: "b", ToolName: "tool-" + key, IsError: true)
        ]);
        _host.Store.AddUsage(id, 5, 1, "model-" + key);
        var report = _host.Insights(token: Token);
        Assert.Equal(2, report.Activity.ToolCalls);
        Assert.Equal(1, report.Activity.ToolErrors);
        Assert.Equal("weekly-plan", Assert.Single(report.Activity.Skills).Name);
        string json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain(key, json);
        Assert.DoesNotContain("private", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(id, json);

        var aggregate = _host.Insights(token: Token, countsOnly: true);
        Assert.Equal(report.Totals, aggregate.Totals);
        Assert.Equal(report.MeteredSessions, aggregate.MeteredSessions);
        Assert.Equal(report.Activity.ToolCalls, aggregate.Activity.ToolCalls);
        Assert.Empty(aggregate.Models);
        Assert.Empty(aggregate.Observations);
        Assert.Empty(aggregate.Activity.Tools);
        Assert.Empty(aggregate.Activity.Skills);
        Assert.DoesNotContain("weekly-plan", JsonSerializer.Serialize(aggregate));
    }

    [Fact]
    public void InsightsRespectProfileBoundariesEvenForAllSourceAndDoNotCreateNewChats()
    {
        using var other = new AgentHost(new Profile(_root.FullName, "other"));
        var outside = other.Store.Create();
        other.Store.Append(outside.Id, new("user", "Separate"));
        other.Store.AddUsage(outside.Id, 35, 20, "outside");
        var report = _host.Insights(1, "all", Token);
        Assert.True(report.Empty);
        Assert.Null(report.PeakHour);
        Assert.Equal(0, report.ActiveDays);
        Assert.Empty(_host.Store.List());
        Assert.Empty(_provider.Requests);
        Assert.Throws<ArgumentException>(() => _host.Insights(source: "discord", token: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _host.Insights(0, token: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _host.Insights(3651, token: Token));
        Assert.Throws<OperationCanceledException>(() => _host.Insights(token: new CancellationToken(true)));
    }
}
