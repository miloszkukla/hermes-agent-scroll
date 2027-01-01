using Hermes.Tools;

namespace Hermes.Cli.Tests;

public sealed class TerminalHelpTests
{
    [Fact]
    public void SurfaceRowsAreUniqueAndOfferOnlyRelevantCommands()
    {
        static string[] Names(TerminalSurface surface)
        {
            var names = TerminalCatalog.BuiltIns(surface).Select(r => r.Name).ToArray();
            Assert.Equal(names.Distinct(StringComparer.OrdinalIgnoreCase), names);
            Assert.All(names, name => Assert.True(name.StartsWith('/') && !name.Any(char.IsWhiteSpace)));
            Assert.Contains("/palette", names);
            Assert.Contains("/redraw", names);
            Assert.Contains("/help", names);
            Assert.Contains("/q", names);
            return names;
        }

        string[] local = Names(TerminalSurface.Local);
        Assert.DoesNotContain("/resume", local);
        Assert.DoesNotContain("/model", local);
        Assert.DoesNotContain("/steer", local);
        Assert.Contains("/pause", local);
        string[] connected = Names(TerminalSurface.Connected);
        Assert.DoesNotContain("/pause", connected);
        Assert.DoesNotContain("/skills", connected);
        Assert.DoesNotContain("/save", connected);
        Assert.Contains("/controls", connected);
        string[] chat = Names(TerminalSurface.Private);
        Assert.Contains("/resume", chat);
        Assert.Contains("/init", chat);
        Assert.Contains("/pause", chat);
        Assert.DoesNotContain("/controls", chat);
    }

    [Fact]
    public async Task PrivateHelpFiltersNamesDescriptionsAndAliasesWithoutCallingAModel()
    {
        using var f = new CliFixture();
        var run = await f.RunWith("/help /REwInd\n/? token estimate\n/help --keep\n/help /no-such-command\n/quit\n", true, "chat");
        Assert.True(run.Code == 0, run.Error);
        Assert.Contains("/rewind", run.Out);
        Assert.Contains("/context", run.Out);
        Assert.Contains("/ctx", run.Out);
        Assert.Contains("/compact", run.Out);
        Assert.Contains("/compress", run.Out);
        Assert.DoesNotContain("/skills", run.Out);
        Assert.DoesNotContain("/curator", run.Out);
        Assert.Contains("No matching commands", run.Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task SkillMetadataIsSearchableWithoutReadingBodiesOrHidingBuiltInsAndBundles()
    {
        using var f = new CliFixture();
        void Guide(string name, string description)
        {
            string path = Directory.CreateDirectory(Path.Combine(f.Profile.Home, "skills", name)).FullName;
            File.WriteAllText(Path.Combine(path, "SKILL.md"), SkillCatalog.Template(name, description, "Never show body text."));
        }
        Guide("special-guide", "Review földer notes.");
        Guide("palette", "Do not replace a built-in.");
        Guide("daily_run", "Shadowed by bundle.");
        Guide("mark-credentials", "Avoid api_key=synthetic-secret-long-example.");
        string folder = Directory.CreateDirectory(Path.Combine(f.Profile.Home, "skill-bundles")).FullName;
        File.WriteAllText(Path.Combine(folder, "daily.yaml"), """
            name: Daily Run
            skills: [special-guide]
            description: Gather yesterday’s notes.
            instruction: Never display instruction text.
            """);
        var bare = await f.RunWith("/help\n/quit\n", true, "chat");
        Assert.Contains("/help skills", bare.Out);
        Assert.DoesNotContain("Review földer notes.", bare.Out);
        var skills = await f.RunWith("/help skills\n/quit\n", true, "chat");
        Assert.Contains("/special-guide", skills.Out);
        Assert.DoesNotContain("replace a built-in", skills.Out);
        Assert.DoesNotContain("Shadowed by bundle", skills.Out);
        Assert.DoesNotContain("Never show body text", skills.Out);
        Assert.DoesNotContain("synthetic-secret", skills.Out);
        var filtered = await f.RunWith("/help FÖLDER\n/help yesterday\n/quit\n", true, "chat");
        Assert.Contains("/special-guide", filtered.Out);
        Assert.Contains("/daily-run", filtered.Out);
        Assert.DoesNotContain("instruction text", filtered.Out);
        Assert.Empty(f.Requests);
        Assert.False(File.Exists(Path.Combine(f.Profile.Home, "skills", ".usage.json")));
    }

    [Fact]
    public async Task ManualFallbackNeedsExplicitInputAndLeavesPendingFilesInPlace()
    {
        using var f = new CliFixture();
        string file = Path.Combine(f.Workspace, "note.md");
        File.WriteAllText(file, "Pending note");
        var run = await f.RunWith($"/attach {file}\n/palette hstry\n/redraw\nsend the file\n/quit\n", true, "chat");
        Assert.Contains("/history", run.Out);
        Assert.Contains("Type one of these commands manually", run.Error);
        Assert.Contains("Redraw requires", run.Error);
        Assert.DoesNotContain('\u001b', run.Out + run.Error);
        var request = Assert.Single(f.Requests);
        Assert.Equal("send the file", request.Messages[^1].Content);
        Assert.Equal("note.md", Assert.Single(request.Messages[^1].Attachments!).Name);
    }

    [Fact]
    public async Task ConnectedNavigationStaysOnTheTerminalAndDoesNotInspectPrivateSkills()
    {
        using var f = new CliFixture();
        string folder = Directory.CreateDirectory(Path.Combine(f.Profile.Home, "skills", "private-guidance")).FullName;
        File.WriteAllText(Path.Combine(folder, "SKILL.md"), SkillCatalog.Template("private-guidance", "Hidden notes", "Hidden guidance."));
        var run = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/help skills\n/? /controls\n/palette ctx\n/redraw\n/quit\n");
        Assert.True(run.Code == 0, run.Error);
        Assert.Contains("No skill shortcuts", run.Out);
        Assert.Contains("/controls", run.Out);
        Assert.Contains("/ctx", run.Out);
        Assert.DoesNotContain("/private-guidance", run.Out + run.Error);
        Assert.Contains("/ctx [all]", run.Out);
        Assert.DoesNotContain('\u001b', run.Out + run.Error);
    }

    [Fact]
    public async Task RedirectedSearchIsPlainAndDoesNotExposeProfileShortcuts()
    {
        using var f = new CliFixture();
        var run = await f.RunWith("/palette vrsn\n/help skills\n/redraw extra\n/help " + new string('a', 150) +
            "\n/quit\n", false, "--interactive");
        Assert.Contains("/version", run.Out);
        Assert.Contains("No skill shortcuts", run.Out);
        Assert.Contains("Use /redraw without arguments", run.Error);
        Assert.Contains("128 characters", run.Error);
        Assert.DoesNotContain('\u001b', run.Out + run.Error);
        Assert.Empty(f.Requests);
    }
}
