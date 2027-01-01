namespace Hermes.Cli.Tests;

public sealed class ReportCommandTests
{
    [Fact]
    public async Task ContextShowsTheSelectedActiveWindowWithoutReadingAnAdditionalTurn()
    {
        using var f = new CliFixture();
        const string question = "Private conversation subject";
        string id = (await f.Ok("-z", question, "--json")).Json.GetProperty("session_id").GetString()!;
        string before = (await f.Ok("sessions", "show", id, "--json")).Out;
        var report = await f.Ok("context", id, "--json");
        var data = report.Json;
        Assert.Equal("local_estimate", data.GetProperty("contextSource").GetString());
        Assert.True(data.GetProperty("contextEstimated").GetBoolean());
        Assert.True(data.GetProperty("contextUsed").GetInt32() > 0);
        Assert.Equal(data.GetProperty("estimatedTotal").GetInt32(),
            data.GetProperty("categories").EnumerateArray().Sum(row => row.GetProperty("tokens").GetInt32()));
        Assert.True(data.GetProperty("headroom").GetInt32() > 0);
        Assert.True(data.GetProperty("toolsets").GetArrayLength() > 0);
        Assert.True(data.GetProperty("messages").GetArrayLength() > 0);
        Assert.DoesNotContain("private", report.Out, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(f.Workspace, report.Out);
        Assert.DoesNotContain(f.ApiKey, report.Out);
        Assert.Equal(report.Out, (await f.Ok("sessions", "context", id[..9], "--json")).Out);
        Assert.Equal(report.Out, (await f.Ok("context", "--session", id, "--json")).Out);
        Assert.Equal(report.Out, (await f.Ok("context", "--session-id", id, "--json")).Out);

        var text = await f.Ok("context", "latest");
        Assert.Contains("Estimated tokens by category", text.Out);
        Assert.DoesNotContain("Toolsets", text.Out);
        var grid = text.Out.Split('\n').Skip(2).Take(5).ToArray();
        Assert.Equal(5, grid.Length);
        Assert.All(grid, row => Assert.Equal(20, row.Trim().Split(' ').Length));
        var details = await f.Ok("context", id, "--all");
        Assert.Contains("User messages", details.Out);
        Assert.Contains("Input headroom", details.Out);
        Assert.Contains("Toolsets", details.Out);
        Assert.Contains("Skill index", details.Out);
        Assert.DoesNotContain(question, details.Out);
        Assert.Equal(details.Out, (await f.Ok("context", id, "details")).Out);
        Assert.Equal(before, (await f.Ok("sessions", "show", id, "--json")).Out);
        Assert.NotEqual(0, (await f.Run("-p", "different", "context", id)).Code);
        Assert.Single(f.Requests);
    }

    [Fact]
    public async Task SlashReportsNeverSubmitAChatPromptAndKeepUsageSeparate()
    {
        using var f = new CliFixture();
        var run = await f.RunWith("hello\n/context all\n/usage\n/insights 7\n/insights --days 14 --source native\n/quit\n",
            true, "chat");
        Assert.True(run.Code == 0, run.Error);
        Assert.Contains("Context estimate", run.Out);
        Assert.Contains("Toolsets", run.Out);
        Assert.Contains("13 in", run.Out);
        Assert.Equal(2, run.Out.Split("Hermes insights").Length - 1);
        Assert.Contains("Messages by weekday", run.Out);
        Assert.Contains("stored-model", run.Out);
        Assert.Single(f.Requests);

        var empty = await f.RunWith("/ctx\n/insights\n/quit\n", true, "-p", "empty", "chat");
        Assert.Contains("Context estimate", empty.Out);
        Assert.Contains("No saved activity", empty.Out);
        Assert.Empty((await f.Ok("-p", "empty", "sessions", "--json")).Json.EnumerateArray());
        Assert.Single(f.Requests);
    }

    [Fact]
    public async Task InsightsExposeAggregateCountsWithoutConversationIdsOrText()
    {
        using var f = new CliFixture();
        string id = (await f.Ok("-z", "Private subject", "--json")).Json.GetProperty("session_id").GetString()!;
        await f.Ok("-r", id, "-m", "temporary", "-z", "Private follow-up");
        var report = await f.Ok("insights", "--source", "native", "--days", "7", "--json");
        Assert.Equal(7, report.Json.GetProperty("days").GetInt32());
        Assert.Equal(2, report.Json.GetProperty("requests").GetInt64());
        Assert.Equal(1, report.Json.GetProperty("meteredSessions").GetInt32());
        Assert.Equal(2, report.Json.GetProperty("models").GetArrayLength());
        Assert.Equal(26, report.Json.GetProperty("totals").GetProperty("inputTokens").GetInt64());
        Assert.Equal(2, report.Json.GetProperty("activity").GetProperty("userMessages").GetInt64());
        Assert.Equal(2, report.Json.GetProperty("activity").GetProperty("assistantMessages").GetInt64());
        Assert.Equal(7, report.Json.GetProperty("weekdays").GetArrayLength());
        Assert.DoesNotContain("private", report.Out, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(id, report.Out);
        Assert.Equal(report.Out, (await f.Ok("insights", "7", "--json")).Out);
        Assert.Equal(30, (await f.Ok("insights", "--json")).Json.GetProperty("days").GetInt32());
        Assert.True((await f.Ok("-p", "other", "insights", "--json")).Json.GetProperty("empty").GetBoolean());
        Assert.Equal(2, f.Requests.Count);
    }

    [Theory]
    [InlineData("context")]
    [InlineData("context", "latest", "--session", "other")]
    [InlineData("context", "latest", "arbitrary")]
    [InlineData("context", "latest", "--format", "stream-json")]
    [InlineData("insights", "--days", "0")]
    [InlineData("insights", "--days", "7", "30")]
    [InlineData("insights", "--source", "discord")]
    [InlineData("insights", "--limit", "0")]
    [InlineData("insights", "--format", "stream-json")]
    [InlineData("chat", "--days", "2")]
    public async Task InvalidReportOptionsAreRejectedBeforeAnyTurn(params string[] args)
    {
        using var f = new CliFixture();
        Assert.Equal(2, (await f.Run(args)).Code);
        Assert.Empty(f.Requests);
    }
}
