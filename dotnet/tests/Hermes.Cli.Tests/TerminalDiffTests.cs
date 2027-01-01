namespace Hermes.Cli.Tests;

public sealed class TerminalDiffTests
{
    // An unborn branch and one untracked file exercise both metadata paths without launching Git.
    private static string LinkedProject(CliFixture f)
    {
        string common = Path.Combine(f.Root, "owner project", ".git");
        Directory.CreateDirectory(Path.Combine(common, "objects"));
        Directory.CreateDirectory(Path.Combine(common, "refs", "heads"));
        string admin = Directory.CreateDirectory(Path.Combine(common, "worktrees", "sample")).FullName;
        string pointer = Path.Combine(f.Workspace, ".git");
        File.WriteAllText(pointer, "gitdir: " + admin + "\n");
        File.WriteAllText(Path.Combine(admin, "commondir"), "../..\n");
        File.WriteAllText(Path.Combine(admin, "gitdir"), pointer + "\n");
        File.WriteAllText(Path.Combine(admin, "HEAD"), "ref: refs/heads/sample\n");
        File.WriteAllText(Path.Combine(f.Workspace, "main file.md"), "Current checkout\n");
        File.WriteAllText(Path.Combine(f.Root, "owner project", "main file.md"), "Sibling content\n");
        return admin;
    }

    [Fact]
    public async Task LinkedMetadataRequiresApprovalForEachPreviewEvenWithYes()
    {
        using var f = new CliFixture();
        string admin = LinkedProject(f);
        var run = await f.RunWith("/diff\nno\n/diff working \"main file.md\"\nyes\n/diff --stat\nn\n/quit\n",
            true, "chat", "--yes", "--read-only");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(3, run.Error.Split("inspect_worktree").Length - 1);
        Assert.Equal(3, run.Error.Split("Allow once?").Length - 1);
        Assert.Equal(2, run.Error.Split("Linked Git metadata review was declined").Length - 1);
        Assert.Contains(f.Workspace, run.Error);
        Assert.Contains(admin, run.Error);
        Assert.Contains("Shared Git metadata", run.Error);
        Assert.Equal(1, run.Out.Split("+Current checkout").Length - 1);
        Assert.DoesNotContain("Sibling content", run.Out + run.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ChangedOrNonreciprocalRoutesNeverProduceADiff()
    {
        using var f = new CliFixture();
        string admin = LinkedProject(f);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var run = f.App(terminal.Input, output, terminal, true).RunAsync(["--home", f.Root, "chat"], f.Token);
        terminal.Send("/diff");
        await terminal.ExpectAsync("Allow once?");
        File.WriteAllText(Path.Combine(admin, "gitdir"), Path.Combine(f.Root, ".git") + "\n");
        terminal.Send("yes", "/diff", "/quit");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.Equal(1, terminal.ToString().Split("Allow once?").Length - 1);
        Assert.DoesNotContain("Current checkout", output.ToString());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RedirectsAndConnectedChatsNeverReadTheLocalCheckout()
    {
        using var f = new CliFixture();
        LinkedProject(f);
        var script = await f.RunWith("/diff\n/quit\n", false, "chat", "--interactive", "--yes");
        var remote = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/diff all\n/quit\n");
        Assert.Contains("interactive terminal", script.Error);
        Assert.Contains("local chat", remote.Error);
        Assert.DoesNotContain("Allow once?", script.Error + remote.Error);
        Assert.DoesNotContain("Current checkout", script.Out + remote.Out);
        Assert.Empty(f.Requests);
    }
}
