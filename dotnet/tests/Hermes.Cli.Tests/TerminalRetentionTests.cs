using Hermes.Application;
using Microsoft.Data.Sqlite;

namespace Hermes.Cli.Tests;

public sealed partial class TerminalRetentionTests
{
    private static string? Receipt(CliFixture f)
    {
        if (!File.Exists(f.Profile.SessionsPath)) return null;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = f.Profile.SessionsPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT policy FROM retention_policies WHERE profile=$profile";
        query.Parameters.AddWithValue("$profile", f.Profile.Name);
        return (string?)query.ExecuteScalar();
    }

    [Fact]
    public async Task StatusIsLocalReadOnlyAndNeverOffersAChoiceImplicitly()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat("Private title", f.Workspace);
        host.Store.Append(chat.Id, new("user", "private transcript"));
        host.Store.Archive(chat.Id, true);
        var session = host.Store.Get(chat.Id);
        var settings = File.ReadAllBytes(f.Profile.SettingsPath);
        var report = await f.Ok("autoprune", "--json");
        Assert.Equal("Undecided", report.Json.GetProperty("choice").GetString());
        Assert.False(report.Json.GetProperty("enabled").GetBoolean());
        Assert.Equal(90, report.Json.GetProperty("days").GetInt32());
        Assert.DoesNotContain("Private title", report.Out);
        Assert.DoesNotContain("private transcript", report.Out);
        Assert.DoesNotContain(f.Workspace, report.Out);
        var text = await f.Ok("autoprune", "status");
        Assert.Contains("History retention", text.Out);
        Assert.Contains("90", text.Out);
        var slash = await f.RunWith("/autoprune\n/AUTOPRUNE STATUS\n/quit\n", true, "chat", "--yes");
        Assert.Equal(0, slash.Code);
        Assert.Equal(2, slash.Out.Split("History retention").Length - 1);
        Assert.DoesNotContain("[y/N]", slash.Error);
        Assert.Null(Receipt(f));
        Assert.Equal(settings, File.ReadAllBytes(f.Profile.SettingsPath));
        Assert.Equal(session, host.Store.Get(chat.Id));
        Assert.Equal("private transcript", Assert.Single(host.Store.Messages(chat.Id)).Content);
        Assert.Single(host.Store.List(archived: true));
        Assert.Empty(host.Store.List());
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("on", "On")]
    [InlineData("enable", "On")]
    [InlineData("yes", "On")]
    [InlineData("off", "Off")]
    [InlineData("disable", "Off")]
    [InlineData("no", "Off")]
    [InlineData("later", "Later")]
    [InlineData("snooze", "Later")]
    public async Task EveryShellChoiceNeedsItsOwnDecisionEvenWithYes(string action, string choice)
    {
        using var f = new CliFixture();
        string prompt = $"Save {choice} for this profile?";
        string details;
        using (var host = new AgentHost(f.Profile, f.CreateProvider))
            details = host.Retention.Review(action, f.Token).Details;
        Assert.Contains("90", details);
        Assert.Contains("no undo", details, StringComparison.OrdinalIgnoreCase);
        foreach (var answer in new[] { "", "\n", "n\n", "yes please\n" })
        {
            var declined = await f.RunWith(answer, true, "autoprune", action, "--yes");
            Assert.NotEqual(0, declined.Code);
            Assert.Contains(prompt, declined.Error);
            Assert.Contains(details, declined.Error);
            Assert.Contains("declined", declined.Error);
            Assert.Null(Receipt(f));
        }
        var result = await f.RunWith("yes\n", true, "autoprune", action, "--yes");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains(prompt, result.Error);
        Assert.Contains(details, result.Error);
        Assert.Contains("History retention", result.Out);
        var receipt = Receipt(f);
        Assert.NotNull(receipt);
        var after = await f.Ok("autoprune", "status", "--format", "json");
        Assert.Equal(choice, after.Json.GetProperty("choice").GetString());
        Assert.Equal(choice == "On", after.Json.GetProperty("enabled").GetBoolean());
        Assert.Equal(choice == "Later", after.Json.TryGetProperty("snoozedUntil", out _));
        Assert.False(after.Json.TryGetProperty("lastRun", out _));
        Assert.Equal(receipt, Receipt(f));
        Assert.False((await f.Ok("autoprune", "--profile", "other", "--json")).Json.GetProperty("enabled").GetBoolean());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task SlashChoicesRemainSeparateAndPreserveHeldAttachments()
    {
        using var f = new CliFixture();
        var file = Path.Combine(f.Workspace, "note.md");
        File.WriteAllText(file, "Pending attachment.");
        var result = await f.RunWith($"/attach {file}\n/autoprune later\ny\n/autoprune on\ny\n/autoprune off\nn\n" +
            "/autoprune status\nRegular prompt\n/quit\n", true, "chat", "--yes");
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(3, result.Error.Split("[y/N]").Length - 1);
        Assert.Contains("Retention choice declined.", result.Error);
        var user = Assert.Single(f.Requests).Messages[^1];
        Assert.Equal("Regular prompt", user.Content);
        Assert.Equal("note.md", Assert.Single(user.Attachments!).Name);
        var status = await f.Ok("autoprune", "--json");
        Assert.Equal("On", status.Json.GetProperty("choice").GetString());
        Assert.False(status.Json.TryGetProperty("lastRun", out _));
    }

    [Theory]
    [InlineData("on")]
    [InlineData("off")]
    [InlineData("later")]
    [InlineData("yes")]
    [InlineData("no")]
    public async Task RedirectedAnswersAndYesCannotGrantPermission(string action)
    {
        using var f = new CliFixture();
        var redirect = await f.RunWith("y\n", false, "autoprune", action, "--yes");
        Assert.NotEqual(0, redirect.Code);
        Assert.Contains("interactive terminal", redirect.Error);
        Assert.DoesNotContain("[y/N]", redirect.Error);
        var typed = await f.RunWith($"/autoprune {action}\n/quit\n", false, "chat", "--interactive", "--yes");
        Assert.DoesNotContain("[y/N]", typed.Error);
        Assert.Null(Receipt(f));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("purge")]
    [InlineData("on yes")]
    [InlineData("status off")]
    [InlineData("off --json")]
    [InlineData("later --format json")]
    [InlineData("on --apply")]
    [InlineData("on --force")]
    [InlineData("on --gateway")]
    [InlineData("on --days 1")]
    [InlineData("on --resume stale")]
    [InlineData("status --format stream-json")]
    public async Task MalformedOrUnsupportedFormsDoNotReachReview(string command)
    {
        using var f = new CliFixture();
        var shell = await f.RunWith("y\n", true, ["autoprune", .. command.Split(' ')]);
        Assert.NotEqual(0, shell.Code);
        Assert.DoesNotContain("[y/N]", shell.Error);
        var slash = await f.RunWith($"/autoprune {command}\n/quit\n", true, "chat", "--yes");
        Assert.DoesNotContain("[y/N]", slash.Error);
        Assert.Null(Receipt(f));
        Assert.Empty(f.Requests);
    }
}
