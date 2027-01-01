using System.Text.Json;
using Hermes.Application;
using Hermes.Context;
using Hermes.Tools;

namespace Hermes.Cli.Tests;

public sealed partial class TerminalBundleTests
{
    private static string BundleFile(CliFixture f) => Path.Combine(f.Profile.Home, "skill-bundles", "fixture.yaml");
    private static string Ledger(CliFixture f) => Path.Combine(f.Profile.Home, "skills", ".usage.json");

    private static string Guide(CliFixture f, string name, string body)
    {
        var folder = Directory.CreateDirectory(Path.Combine(f.Profile.Home, "skills", name));
        string path = Path.Combine(folder.FullName, "SKILL.md");
        File.WriteAllText(path, SkillCatalog.Template(name, "A test guide.", body));
        return path;
    }

    private static string Seed(CliFixture f)
    {
        string path = BundleFile(f);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
            name: Daily Run
            skills: [first-guide, second-guide, nowhere, hidden-guide]
            description: Two related skills.
            instruction: Verify the output.
            """);
        Guide(f, "daily-run", "Colliding skill must stay inactive.");
        Guide(f, "second-guide", "Review the other source.");
        string hidden = Guide(f, "hidden-guide", "Unavailable guide.");
        File.WriteAllText(hidden, "---\nname: hidden-guide\ndescription: Check\nplatforms: [unsupported]\n---\nUnavailable guide.");
        return Guide(f, "first-guide", "Consult @file:private.md as an example.\n/quit");
    }

    [Fact]
    public async Task DiscoveryIncludesAllMembersAndNoModelCall()
    {
        using var f = new CliFixture();
        Seed(f);
        var run = await f.RunWith("/bundles\n/bundles show daily_run\n/bundles reload\n/quit\n", true, "chat");
        Assert.True(run.Code == 0, run.Error);
        Assert.Contains("/daily-run", run.Out);
        Assert.Contains("Daily Run", run.Out);
        Assert.Contains("Two related skills.", run.Out);
        Assert.Contains("first-guide", run.Out);
        Assert.Contains("nowhere", run.Out);
        Assert.Contains("hidden-guide", run.Out);
        Assert.Contains("Verify the output.", run.Out);
        Assert.Contains("Loaded 1 bundles.", run.Out);
        Assert.DoesNotContain("Consult @file:", run.Out);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.False(File.Exists(Ledger(f)));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/daily-run")]
    [InlineData("  /DAILY_RUN")]
    public async Task LiteralSubmissionWinsOverTheSameNamedSkillAndDoesNotInterpretItsContents(string command)
    {
        using var f = new CliFixture();
        Seed(f);
        File.WriteAllText(Path.Combine(f.Workspace, "private.md"), "This file must never be embedded.");
        const string instruction = "/clear and @file:private.md are literal examples";
        string text = command + " " + instruction + "\ny\n/quit\n";
        var run = await f.RunWith(text, true, "chat", "--yes", "--model", "chosen-model");
        Assert.True(run.Code == 0, run.Error);
        Assert.Contains("skill_bundle", run.Error);
        Assert.Equal(1, run.Error.Split("Allow once?").Length - 1);
        Assert.Contains("Loaded   first-guide, second-guide", run.Error);
        Assert.Contains("Missing   nowhere", run.Error);
        Assert.Contains("Disabled   hidden-guide", run.Error);
        Assert.Contains("chosen-model", run.Error);
        Assert.DoesNotContain("workspace_references", run.Error);
        Assert.DoesNotContain("Unavailable guide.", run.Error);
        Assert.DoesNotContain("This file must never be embedded.", run.Error);
        var request = Assert.Single(f.Requests);
        Assert.Equal("chosen-model", request.Options.Model);
        var message = Assert.Single(request.Messages, m => m.Role == "user");
        Assert.True(AttachedContext.IsExpanded(message.Content));
        Assert.False(message.Attachments?.Count > 0);
        Assert.Contains(instruction, message.Content);
        Assert.Contains("Consult @file:private.md as an example.", message.Content);
        Assert.Contains("Review the other source.", message.Content);
        Assert.DoesNotContain("Colliding skill", message.Content);
        Assert.DoesNotContain("This file must never be embedded.", message.Content);
        Assert.Contains(message.Content, run.Error);
        Assert.DoesNotContain(message.Content, run.Out);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        string id = Assert.Single(host.Store.List()).Id;
        Assert.Equal(message.Content, Assert.Single(host.Store.Messages(id), m => m.Role == "user").Content);
        Assert.Empty(host.Store.QueuedInputs(id));
        var ledger = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Ledger(f)));
        Assert.Equal(1, ledger.GetProperty("first-guide").GetProperty("use_count").GetInt32());
        Assert.Equal(1, ledger.GetProperty("second-guide").GetProperty("use_count").GetInt32());
        Assert.False(ledger.TryGetProperty("daily-run", out _));
    }

    [Fact]
    public async Task DeclineNeedsDeliberateReentryAndCreatesNoChatDraftOrUsage()
    {
        using var f = new CliFixture();
        Seed(f);
        var run = await f.RunWith("/daily-run details\nn\n/draft\n/quit\n", true, "chat", "--yes");
        Assert.Contains("Bundle declined.", run.Error);
        Assert.Equal(1, run.Error.Split("Allow once?").Length - 1);
        Assert.DoesNotContain("Using skills", run.Error);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
        Assert.False(File.Exists(Ledger(f)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RetryRequiresAnotherReviewOfTheSavedSnapshotAndPreservesUsage()
    {
        using var f = new CliFixture();
        string file = Seed(f);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        var first = await f.RunWith("/daily-run original\ny\n/quit\n", true, "chat", "-r", chat.Id);
        Assert.True(first.Code == 0, first.Error);
        var source = Assert.Single(f.Requests).Messages[^1];
        File.AppendAllText(file, "\nNever include this changed guide.");
        var decline = await f.RunWith("/retry\nn\n/quit\n", true, "chat", "-r", chat.Id, "--yes");
        Assert.Contains(source.Content, decline.Error);
        Assert.Contains("Retry declined", decline.Error);
        Assert.Single(f.Requests);
        var approved = await f.RunWith("/retry\ny\n/quit\n", true, "chat", "-r", chat.Id, "--yes");
        Assert.Contains(source.Content, approved.Error);
        Assert.DoesNotContain("Never include this changed guide.", approved.Error);
        Assert.Equal(2, f.Requests.Count);
        Assert.Equal(source.Content, f.Requests.Last().Messages[^1].Content);
        var ledger = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Ledger(f)));
        Assert.Equal(1, ledger.GetProperty("first-guide").GetProperty("use_count").GetInt32());
    }

    [Fact]
    public async Task DisabledOrChatOnlyAccessNeverFallsThroughToAnIndividualSkill()
    {
        using var f = new CliFixture();
        Seed(f);
        var noTools = await f.RunWith("/daily-run secret\n/quit\n", true, "chat", "--chat-only");
        Assert.DoesNotContain("Allow once?", noTools.Error);
        Assert.Contains("Enable Skills", noTools.Error);
        f.Profile.Save(f.Profile.Load() with { DisabledToolsets = Toolset.Skills });
        var off = await f.RunWith("/daily-run secret\n/bundles\n/quit\n", true, "chat");
        Assert.DoesNotContain("Allow once?", off.Error);
        Assert.Contains("Skills toolset is disabled", off.Error);
        var shell = await f.RunWith("y\n", true, "bundles", "delete", "daily-run");
        Assert.NotEqual(0, shell.Code);
        Assert.True(File.Exists(BundleFile(f)));
        Assert.False(File.Exists(Ledger(f)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task BuiltInAndAmbiguousAliasesDoNotShadowCommandsOrActivateTheMatchingSkill()
    {
        using var f = new CliFixture();
        Seed(f);
        string folder = Path.GetDirectoryName(BundleFile(f))!;
        File.WriteAllText(Path.Combine(folder, "also.yaml"), "name: Daily Run\nskills: [first-guide]");
        File.WriteAllText(Path.Combine(folder, "status.yaml"), "name: Status\nskills: [second-guide]");
        var run = await f.RunWith("/bundles\n/status\n/daily_run message\n/quit\n", true, "chat", "--yes");
        Assert.Contains("built-in", run.Out);
        Assert.Contains("ambiguous or unavailable", run.Error);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.DoesNotContain("Colliding skill must stay inactive", run.Out + run.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task DisappearingShortcutCannotSilentlyRunTheSameNamedGuide()
    {
        using var f = new CliFixture();
        Seed(f);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var run = f.App(terminal.Input, output, terminal, true).RunAsync(["--home", f.Root, "chat"], f.Token);
        await terminal.ExpectAsync("you › ");
        terminal.Send("/bundles");
        await terminal.ExpectAsync("you › ");
        Assert.Contains("/daily-run", output.ToString());
        File.Delete(BundleFile(f));
        terminal.Send("/bundles reload", "/daily_run", "/quit");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.Contains("ambiguous or unavailable", terminal.ToString());
        Assert.Empty(f.Requests);
        Assert.False(File.Exists(Ledger(f)));
    }

    [Theory]
    [InlineData("guide")]
    [InlineData("definition")]
    [InlineData("profile")]
    [InlineData("pause")]
    [InlineData("queue")]
    public async Task MutationDuringReviewDoesNotAdmitThePrompt(string change)
    {
        using var f = new CliFixture();
        string guide = Seed(f);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var run = f.App(terminal.Input, output, terminal, true).RunAsync(["--home", f.Root, "chat", "-r", chat.Id], f.Token);
        terminal.Send("/daily-run");
        Assert.Contains("Consult @file:", await terminal.ExpectAsync("Allow once?"));
        switch (change)
        {
            case "guide": File.AppendAllText(guide, "\nChanged after review."); break;
            case "definition": File.AppendAllText(BundleFile(f), "\n# Changed after review."); break;
            case "profile": f.Profile.Save(f.Profile.Load() with { DisabledToolsets = Toolset.Skills }); break;
            case "pause": host.Pause.Engage(); break;
            case "queue": host.Store.EnqueueInput(chat.Id, "Preserve this queue", []); break;
        }
        terminal.Send("y", "/quit");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.Empty(host.Store.Messages(chat.Id));
        Assert.Empty(f.Requests);
        Assert.False(File.Exists(Ledger(f)));
        if (change == "queue") Assert.Equal("Preserve this queue", Assert.Single(host.Store.QueuedInputs(chat.Id)).Text);
    }
}
