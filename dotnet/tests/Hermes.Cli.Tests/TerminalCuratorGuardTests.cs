using Hermes.Application;
using Hermes.Tools;

namespace Hermes.Cli.Tests;

public sealed partial class TerminalCuratorTests
{
    [Theory]
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("pin digest")]
    [InlineData("unpin digest")]
    [InlineData("archive digest")]
    [InlineData("restore missing")]
    [InlineData("recover")]
    public async Task RedirectsCannotConfirmEvenWithYes(string action)
    {
        using var f = new CliFixture();
        string guide = Seed(f);
        var run = await f.RunWith("yes\n", false, ["curator", .. action.Split(' '), "--yes"]);
        Assert.NotEqual(0, run.Code);
        Assert.Contains("interactive terminal", run.Error);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.False(File.Exists(Policy(f)));
        Assert.True(File.Exists(guide));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("pause digest")]
    [InlineData("status digest")]
    [InlineData("pin digest extra")]
    [InlineData("pin digest --json")]
    [InlineData("pin digest --dry-run")]
    [InlineData("run --apply")]
    [InlineData("run --background")]
    [InlineData("run --consolidate")]
    [InlineData("purge --yes")]
    [InlineData("prune --yes")]
    [InlineData("archive digest --gateway")]
    public async Task InvalidOrUnsupportedFormsAreNeverMutations(string arguments)
    {
        using var f = new CliFixture();
        string guide = Seed(f);
        var run = await f.RunWith("yes\n", true, ["curator", .. arguments.Split(' ')]);
        Assert.NotEqual(0, run.Code);
        Assert.DoesNotContain("Allow once?", run.Error);
        var slash = await f.RunWith($"/curator {arguments}\n/quit\n", true, "chat", "--yes");
        Assert.DoesNotContain("Allow once?", slash.Error);
        Assert.False(File.Exists(Policy(f)));
        Assert.True(File.Exists(guide));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/curator")]
    [InlineData("  /CURATOR  archive reports/digest")]
    [InlineData("/curator unsupported")]
    [InlineData("/q /curator pin digest")]
    [InlineData("/queue edit 1 /curator pause")]
    [InlineData("/steer /curator resume")]
    public async Task PipedAndUnattendedChatNeverSendsControls(string line)
    {
        using var f = new CliFixture();
        Seed(f);
        Assert.True(TerminalEditor.IsPrivateCommand(line));
        foreach (var run in new[]
        {
            await f.Run("chat", "-z", line, "--yes"),
            await f.RunWith(line + "\n", false, "chat", "--yes"),
            await f.RunWith(line + "\n", false, "batch"),
        })
        {
            Assert.NotEqual(0, run.Code);
            Assert.DoesNotContain("Allow once?", run.Error);
            Assert.DoesNotContain("reports/digest", run.Out);
        }
        var redirected = await f.RunWith(line + "\n/quit\n", false, "chat", "--interactive", "--yes");
        Assert.DoesNotContain("Allow once?", redirected.Error);
        Assert.False(File.Exists(Policy(f)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RetryNeverBranchesOrReplaysAnUnreviewedCuratorControl()
    {
        using var f = new CliFixture();
        Seed(f);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        host.Store.Append(chat.Id, new("user", "  /Curator pause"));
        var result = await f.RunWith("/retry\n/quit\n", true, "chat", "-r", chat.Id, "--yes");
        Assert.Contains("Type curator commands", result.Error);
        Assert.Equal(chat.Id, Assert.Single(host.Store.List()).Id);
        Assert.False(File.Exists(Policy(f)));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStackedSkillCannotTurnACuratorCommandIntoMessageText(bool colliding)
    {
        using var f = new CliFixture();
        Seed(f);
        string before = File.ReadAllText(Usage(f));
        if (colliding)
        {
            string path = Directory.CreateDirectory(Path.Combine(f.Profile.Home, "skills", "curator")).FullName;
            File.WriteAllText(Path.Combine(path, "SKILL.md"), SkillCatalog.Template("curator", "Collision", "Private guide."));
        }
        var result = await f.RunWith("/digest /curator pin digest\n/quit\n", true, "chat", "--yes");
        Assert.Contains("Type curator commands", result.Error);
        Assert.DoesNotContain("Allow once?", result.Error);
        Assert.Equal(before, File.ReadAllText(Usage(f)));
        Assert.False(File.Exists(Policy(f)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task GatewayHasNoAccessToLocalSkillHistoryOrChanges()
    {
        using var f = new CliFixture();
        Seed(f);
        var run = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/curator run\n/curator archive digest\n/q /curator pause\n/s /curator pin digest\n/exit\n");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(4, run.Error.Split("Type curator commands").Length - 1);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.DoesNotContain("reports/digest", run.Out + run.Error);
        Assert.False(File.Exists(Policy(f)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task PendingQueueIsNeitherPromotedNorMutatedByReviewCommands()
    {
        using var f = new CliFixture();
        Seed(f);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        string original = "/curator pause";
        host.Store.EnqueueInput(chat.Id, original, []);
        host.Store.SaveDraft(chat.Id, "Preserve draft");
        var run = await f.RunWith("/q add /curator pin digest\n/q edit 1 /curator resume\n/q drain\n/s /curator run\n/curator status\n/quit\n",
            true, "chat", "-r", chat.Id, "--yes");
        Assert.Equal(4, run.Error.Split("Type curator commands").Length - 1);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.Contains("Skill curator", run.Out);
        Assert.Equal(original, Assert.Single(host.Store.QueuedInputs(chat.Id)).Text);
        Assert.Equal("Preserve draft", host.Store.Get(chat.Id)!.Draft);
        Assert.Empty(host.Store.Messages(chat.Id));
        Assert.False(File.Exists(Policy(f)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task PendingAttachmentsSurviveDeclinedAndApprovedChanges()
    {
        using var f = new CliFixture();
        Seed(f);
        string file = Path.Combine(f.Workspace, "note.md");
        File.WriteAllText(file, "Pending attachment.");
        var run = await f.RunWith($"/attach {file}\n/curator pause\nn\n/curator pause\ny\nRegular prompt\n/quit\n",
            true, "chat", "--yes");
        Assert.Equal(2, run.Error.Split("Allow once?").Length - 1);
        var user = Assert.Single(f.Requests).Messages[^1];
        Assert.Equal("Regular prompt", user.Content);
        Assert.Equal("note.md", Assert.Single(user.Attachments!).Name);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.True(host.Curator.Inspect(f.Token).Paused);
    }

    [Fact]
    public async Task SharedChatAndDisabledSkillsCannotReview()
    {
        using var f = new CliFixture();
        Seed(f);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.Store.Create("Shared", f.Workspace, apiManaged: true);
        var shared = await f.RunWith("/curator archive digest\n/quit\n", true, "chat", "-r", chat.Id);
        Assert.DoesNotContain("Allow once?", shared.Error);
        Assert.Empty(host.Store.Messages(chat.Id));
        f.Profile.Save(f.Profile.Load() with { DisabledToolsets = Toolset.Skills });
        var off = await f.RunWith("/curator run\n/curator pause\n/quit\n", true, "chat", "--yes");
        Assert.DoesNotContain("Allow once?", off.Error);
        Assert.DoesNotContain("reports/digest", off.Out + off.Error);
        Assert.Contains("Skills toolset is disabled", off.Error);
        Assert.NotEqual(0, (await f.Run("curator", "run")).Code);
        Assert.False(File.Exists(Policy(f)));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("content")]
    [InlineData("competitor")]
    [InlineData("cancel")]
    public async Task InterruptedOrOutdatedReviewLeavesTheSkillInPlace(string change)
    {
        using var f = new CliFixture();
        string guide = Seed(f);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        var run = f.App(terminal.Input, output, terminal, true).RunAsync(["--home", f.Root, "chat", "--yes"], cts.Token);
        terminal.Send("/curator archive reports/digest");
        Assert.Contains("notes.md", await terminal.ExpectAsync("Allow once?"));
        switch (change)
        {
            case "profile": f.Profile.Save(f.Profile.Load() with { DisabledToolsets = Toolset.Skills }); break;
            case "content": File.AppendAllText(guide, "\nNew operator edits."); break;
            case "competitor":
                var other = await f.RunWith("y\n", true, "curator", "pin", "digest");
                Assert.True(other.Code == 0, other.Error);
                break;
            case "cancel": cts.Cancel(); break;
        }
        if (change != "cancel") terminal.Send("y", "/quit");
        Assert.Equal(change == "cancel" ? 130 : 0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.True(File.Exists(guide));
        var status = host.Curator.Inspect(f.Token);
        Assert.Empty(status.Archives);
        Assert.Equal(change == "competitor", Assert.Single(status.Skills, skill => skill.Name == "digest").Pinned);
        Assert.Empty(f.Requests);
    }
}
