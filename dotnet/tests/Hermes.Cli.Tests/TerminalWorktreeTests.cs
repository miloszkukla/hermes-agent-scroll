using Hermes.Application;
using Hermes.Tools.Tests;

namespace Hermes.Cli.Tests;

public sealed class TerminalWorktreeTests
{
    private static string Sibling(CliFixture f)
    {
        string sibling = Path.Join(f.Root, "second checkout");
        WorktreeFixture.Register(f.Workspace, sibling, relative: true);
        return sibling;
    }

    private static void Untouched(CliFixture f)
    {
        Assert.False(Directory.Exists(Path.Join(f.Workspace, ".worktrees")));
        Assert.False(Directory.Exists(Path.Join(f.Workspace, ".git", "worktrees")));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ListAndDryRunNeverVisitOrPruneEvenAMissingSibling()
    {
        using var f = new CliFixture();
        string commit = WorktreeFixture.Create(f.Workspace);
        string sibling = Sibling(f);
        Directory.Move(sibling, sibling + "-moved");
        string admin = Path.Join(f.Workspace, ".git", "worktrees", "sample");
        File.WriteAllText(Path.Join(admin, "locked"), "private lock reason");
        string registration = File.ReadAllText(Path.Join(admin, "gitdir"));
        foreach (var (run, dryRun) in new[]
        {
            (await f.RunWith("", true, "worktree"), false),
            (await f.RunWith("", true, "worktree", "list", "--read-only"), false),
            (await f.RunWith("", true, "worktree", "prune", "--dry-run"), true),
            (await f.RunWith("", true, "worktree", "gc", "-n"), true),
            (await f.RunWith("/worktree clean -n\n/quit\n", true, "chat"), true),
            (await f.RunWith("/worktree ls\n/quit\n", true, "chat"), false),
            (await f.RunWith("", true, "worktree", "show"), false),
            (await f.RunWith("/worktree status\n/quit\n", true, "chat"), false),
            (await f.RunWith("/worktree prune --dry-run\n/quit\n", true, "chat"), true)
        })
        {
            Assert.True(run.Code == 0, run.Error);
            Assert.Contains("Verified", run.Out);
            Assert.Contains(commit, run.Out);
            Assert.Contains("linked/sample   •   Registered   •   locked", run.Out);
            Assert.DoesNotContain("private lock reason", run.Out + run.Error);
            Assert.DoesNotContain("Missing", run.Out);
            Assert.DoesNotContain("Allow once?", run.Error);
            Assert.Contains(dryRun ? "Removal eligibility is unknown" : "Worktree registry", run.Out);
        }
        var missing = await f.RunWith("y\n", true, "worktree", "audit", "linked/sample");
        Assert.Equal(1, missing.Code);
        Assert.Contains("audit_worktree", missing.Error);
        Assert.Contains("Missing", missing.Out);
        Assert.Contains("Staged   unknown", missing.Out);
        Assert.Equal(registration, File.ReadAllText(Path.Join(admin, "gitdir")));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task IncompleteRegistryIsVisibleAndDoesNotAuthorizeCreation()
    {
        using var f = new CliFixture();
        WorktreeFixture.Create(f.Workspace);
        Sibling(f);
        string metadata = Path.Join(f.Workspace, ".git", "worktrees", "sample");
        File.WriteAllText(Path.Join(metadata, "HEAD.lock"), "operator-private");
        var result = await f.RunWith("", true, "worktree", "list");
        Assert.Equal(1, result.Code);
        Assert.Contains("Incomplete registry", result.Out);
        Assert.Contains("linked/sample   •   Unknown", result.Out);
        Assert.DoesNotContain("operator-private", result.Out + result.Error);
        var create = await f.RunWith("y\n", true, "worktree", "new", "review", "--yes");
        Assert.NotEqual(0, create.Code);
        Assert.DoesNotContain("Allow once?", create.Error);
        Assert.False(Directory.Exists(Path.Join(f.Workspace, ".worktrees")));
        Assert.True(File.Exists(Path.Join(metadata, "HEAD.lock")));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task PartialAuditKeepsCountsUnknownAndNeverImpliesACleanCheckout()
    {
        using var f = new CliFixture();
        WorktreeFixture.Create(f.Workspace);
        File.WriteAllText(Path.Join(f.Workspace, ".git", "index"), "broken index");
        var result = await f.RunWith("", true, "worktree", "audit");
        Assert.Equal(1, result.Code);
        Assert.Contains("Unknown", result.Out);
        Assert.Contains("Staged   unknown   Unstaged   unknown   Untracked   unknown", result.Out);
        Assert.DoesNotContain("Clean", result.Out);
        Assert.DoesNotContain("Allow once?", result.Error);
        Untouched(f);
    }

    [Fact]
    public async Task InspectingMainFromLinkedRequiresTwoIndependentApprovals()
    {
        using var f = new CliFixture();
        WorktreeFixture.Create(f.Workspace);
        string sibling = Sibling(f);
        File.WriteAllText(Path.Join(f.Workspace, "report.md"), "changed");
        string[] args = ["worktree", "audit", "main", "--workspace", sibling, "--yes"];
        var denied = await f.RunWith("n\n", true, args);
        Assert.Equal(1, denied.Code);
        Assert.Contains("inspect_worktree_registry", denied.Error);
        Assert.DoesNotContain("audit_worktree", denied.Error);
        Assert.DoesNotContain("Local worktree audit", denied.Out);
        var once = await f.RunWith("y\nn\n", true, args);
        Assert.Equal(1, once.Code);
        Assert.Contains("audit_worktree", once.Error);
        Assert.DoesNotContain("Local worktree audit", once.Out);
        var both = await f.RunWith("y\ny\n", true, args);
        Assert.True(both.Code == 0, both.Error);
        Assert.Equal(2, both.Error.Split("Allow once?").Length - 1);
        Assert.Contains(sibling, both.Error);
        Assert.Contains(f.Workspace, both.Error);
        Assert.Contains("Changed", both.Out);
        Assert.Contains("Unstaged   1", both.Out);
        var current = await f.RunWith("/worktree audit\ny\n/quit\n", true, "chat", "--workspace", sibling);
        Assert.Equal(1, current.Error.Split("Allow once?").Length - 1);
        Assert.Contains("Clean", current.Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ShellCreationShowsExactApprovalAndCopiesOnlyTheCommittedVersion()
    {
        using var f = new CliFixture();
        string head = WorktreeFixture.Create(f.Workspace);
        string git = Path.Join(f.Workspace, ".git");
        string checkout = Path.Join(f.Workspace, ".worktrees", "review-1");
        string admin = Path.Join(git, "worktrees", "review-1");
        string original = Path.Join(f.Workspace, "report.md");
        File.WriteAllText(original, "uncommitted");
        File.WriteAllText(Path.Join(f.Workspace, "local.md"), "private local notes");
        string[] args = ["worktree", "new", "review-1", "--yes"];
        var declined = await f.RunWith("n\n", true, args);
        Assert.Equal(1, declined.Code);
        Assert.Contains("Allow once?", declined.Error);
        Untouched(f);
        var result = await f.RunWith("yes\n", true, args);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(1, result.Error.Split("Allow once?").Length - 1);
        foreach (string expected in new[] { "create_worktree", head, checkout, admin, "Creation receipt",
            "Files   1 (7 bytes)", "File mode, object ID and path", "100644", "report.md" })
            Assert.Contains(expected, result.Error);
        Assert.DoesNotContain("private local notes", result.Error + result.Out);
        Assert.Contains("linked/review-1", result.Out);
        Assert.Contains("locked, detached", result.Out);
        Assert.Equal("Status\n", File.ReadAllText(Path.Join(checkout, "report.md")));
        Assert.False(File.Exists(Path.Join(checkout, "local.md")));
        Assert.Equal("uncommitted", File.ReadAllText(original));
        Assert.Equal("ref: refs/heads/main\n", File.ReadAllText(Path.Join(git, "HEAD")));
        Assert.Equal(head, File.ReadAllText(Path.Join(admin, "HEAD")).TrimEnd());
        Assert.True(File.Exists(Path.Join(admin, "locked")));
        Assert.Equal(f.Workspace, f.Profile.Load().Workspace);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task SlashCreationLeavesChatDraftQueueAndWorkspaceInPlace()
    {
        using var f = new CliFixture();
        WorktreeFixture.Create(f.Workspace);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        host.Store.EnqueueInput(chat.Id, "held", []);
        host.Store.SaveDraft(chat.Id, "Preserve draft");
        var run = await f.RunWith("/worktree new review\ny\n/worktree list\n/quit\n", true, "chat", "-r", chat.Id, "--yes");
        Assert.True(run.Code == 0, run.Error);
        Assert.Contains("Created locked, detached", run.Out);
        Assert.Contains("linked/review   •   Registered", run.Out);
        Assert.Equal("held", Assert.Single(host.Store.QueuedInputs(chat.Id)).Text);
        var session = Assert.Single(host.Store.List());
        Assert.Equal(chat.Id, session.Id);
        Assert.Equal("Preserve draft", host.Store.Get(chat.Id)!.Draft);
        Assert.Equal(f.Workspace, session.Workspace);
        Assert.Empty(host.Store.Messages(chat.Id));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task PendingAttachmentSurvivesDeclinedAndApprovedCreation()
    {
        using var f = new CliFixture();
        WorktreeFixture.Create(f.Workspace);
        string file = Path.Join(f.Workspace, "report.md");
        var run = await f.RunWith($"/attach {file}\n/worktree new demo\nn\n/worktree new demo\ny\nRegular prompt\n/quit\n",
            true, "chat", "--yes");
        Assert.Equal(2, run.Error.Split("Allow once?").Length - 1);
        Assert.Contains("linked/demo", run.Out);
        var user = Assert.Single(f.Requests).Messages[^1];
        Assert.Equal("Regular prompt", user.Content);
        Assert.Equal("report.md", Assert.Single(user.Attachments!).Name);
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("default")]
    [InlineData("head")]
    [InlineData("pause")]
    [InlineData("cancel")]
    public async Task ApprovalCannotOutliveTheSelectionOrPermission(string change)
    {
        using var f = new CliFixture();
        WorktreeFixture.Create(f.Workspace);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        var run = f.App(terminal.Input, output, terminal, true).RunAsync(["--home", f.Root, "chat", "--yes"], cts.Token);
        terminal.Send("/worktree new review");
        Assert.Contains("report.md", await terminal.ExpectAsync("Allow once?"));
        switch (change)
        {
            case "profile": f.Profile.Save(f.Profile.Load() with { Access = AccessMode.ReadOnly }); break;
            case "default": f.Profile.Save(f.Profile.Load() with { Workspace = null }); break;
            case "head": File.WriteAllText(Path.Join(f.Workspace, ".git", "HEAD"), "invalid"); break;
            case "pause": new DispatchPause(f.Profile).Engage("private reason"); break;
            case "cancel": cts.Cancel(); break;
        }
        if (change != "cancel") terminal.Send("y", "/quit");
        Assert.Equal(change == "cancel" ? 130 : 0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.DoesNotContain("private reason", terminal.ToString());
        Assert.DoesNotContain("Created locked", output.ToString());
        Untouched(f);
    }
}
