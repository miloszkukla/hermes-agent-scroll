using Hermes.Tools;

namespace Hermes.Cli.Tests;

public sealed class TerminalCommandHelpTests
{
    [Fact]
    public async Task PrivateLookupByCategoryAndRetiredNameKeepsStagedAttachments()
    {
        using var f = new CliFixture();
        var note = Path.Combine(f.Workspace, "note.md");
        File.WriteAllText(note, "Only send this after the user asks.");
        var result = await f.RunWith($"/attach {note}\n/help Workspace\n/? /snap\n/help backup\n/help /update\n" +
            "/help /export\n/HELP /reload-mcp\n/HELP /set-home\n/help /sessions\n/help /subgoal\nsend once\n/quit\n", true, "chat");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("/rollback [ID]", result.Out);
        Assert.Contains("/retain-version CHECKPOINT_ID PATH", result.Out);
        Assert.Contains("/save-retained ID --as NEW_PATH", result.Out);
        Assert.Contains("/snap is retired.", result.Out);
        Assert.Contains("hermes-dotnet backup", result.Out);
        Assert.Contains("/update is unavailable", result.Out);
        foreach (var preserved in new[] { "/export", "/reload-mcp", "/set-home", "/sessions", "/subgoal" })
        {
            Assert.Contains(preserved, result.Out);
            Assert.DoesNotContain(preserved + " is retired.", result.Out + result.Error);
        }
        var prompt = Assert.Single(f.Requests).Messages[^1];
        Assert.Equal("send once", prompt.Content);
        Assert.Equal("note.md", Assert.Single(prompt.Attachments!).Name);
    }

    [Fact]
    public async Task RetiredShortcutsNeverRunSkillsOrExecuteTheirSuggestedReplacement()
    {
        using var f = new CliFixture();
        string dir = Directory.CreateDirectory(Path.Combine(f.Profile.Home, "skills", "snapshot")).FullName;
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), SkillCatalog.Template("snapshot", "Hidden shortcut", "Do not run."));
        string[] names = ["commands", "switch", "session", "snapshot", "snap", "generate_pet",
            "hatch", "reload_mcp", "topup", "subscription", "upgrade", "heartbeat", "hb", "proactive", "import"];
        string input = string.Concat(names.Select(name => "/" + name.ToUpperInvariant() + " private-suffix\n"));
        var result = await f.RunWith(input + "/help skills\n/quit\n", true, "chat");
        Assert.True(result.Code == 0, result.Error);
        foreach (var name in names) Assert.Contains("/" + name.Replace('_', '-') + " is retired.", result.Error);
        Assert.Contains("Use /help", result.Error);
        Assert.Contains("Use /resume", result.Error);
        Assert.Contains("Purchases are unavailable", result.Error);
        Assert.Contains("Use /loop", result.Error);
        Assert.DoesNotContain("private-suffix", result.Error + result.Out);
        Assert.DoesNotContain("Hidden shortcut", result.Out);
        Assert.DoesNotContain("Do not run", result.Out);
        Assert.False(File.Exists(Path.Combine(f.Profile.Home, "skills", ".usage.json")));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ConnectedPagesAndSearchStayLocalAndExcludePrivateCommands()
    {
        using var f = new CliFixture();
        var run = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/help 1\n/? 2\n/help 999999999999999999\n/help 0\n/help /heartbeat\n/commands\n/help /queue\n/quit\n");
        Assert.True(run.Code == 0, run.Error);
        Assert.Contains("Page 1 of ", run.Out);
        Assert.Contains("Page 2 of ", run.Out);
        Assert.Contains("Choose a help page", run.Error);
        Assert.Contains("/heartbeat", run.Out);
        Assert.DoesNotContain("/heartbeat is retired", run.Out);
        Assert.Contains("/commands is retired.", run.Error);
        Assert.DoesNotContain("clear | hold | drain", run.Out);
        Assert.Contains("clear | drain", run.Out);
        Assert.DoesNotContain("/retain-version", run.Out);
        Assert.DoesNotContain("/skills", run.Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task SearchBoundsAndSeparatesLookupFromPalette()
    {
        using var f = new CliFixture();
        var run = await f.RunWith("/help /rollback-suffix\n/help /verbs\u2066direction\n/help " +
            new string('a', 129) + "\n/help /commands\n/quit\n", true, "chat");
        Assert.Contains("No matching commands.", run.Out);
        Assert.Contains("up to 128 characters", run.Error);
        Assert.Contains("/commands is retired.", run.Out);
        Assert.DoesNotContain("direction", run.Out + run.Error);
        Assert.DoesNotContain("picker needs", run.Out + run.Error);
        Assert.Empty(f.Requests);
    }
}
