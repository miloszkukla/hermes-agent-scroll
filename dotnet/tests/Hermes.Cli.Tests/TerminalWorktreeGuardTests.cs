using Hermes.Application;
using Hermes.Tools.Tests;

namespace Hermes.Cli.Tests;

public sealed class TerminalWorktreeGuardTests
{
    [Theory]
    [InlineData("prune")]
    [InlineData("prune --yes")]
    [InlineData("prune --dry-run extra")]
    [InlineData("remove main")]
    [InlineData("clean")]
    [InlineData("gc --yes")]
    [InlineData("create typo --dry-run")]
    [InlineData("add typo -n")]
    [InlineData("new")]
    [InlineData("new ../outside")]
    [InlineData("new --yes")]
    [InlineData("new review extra")]
    [InlineData("new review --gateway")]
    [InlineData("new review --json")]
    [InlineData("new review --dry-run")]
    [InlineData("new demo.lock")]
    [InlineData("audit linked/../main")]
    [InlineData("audit /tmp")]
    [InlineData("list linked/sample")]
    public async Task UnsupportedActionsNeverMutateOrPrompt(string arguments)
    {
        using var f = new CliFixture();
        WorktreeFixture.Create(f.Workspace);
        var run = await f.RunWith("yes\n", true, ["worktree", .. arguments.Split(' ')]);
        Assert.NotEqual(0, run.Code);
        Assert.DoesNotContain("Allow once?", run.Error);
        var slash = await f.RunWith($"/worktree {arguments}\n/quit\n", true, "chat", "--yes");
        Assert.DoesNotContain("Allow once?", slash.Error);
        Assert.False(Directory.Exists(Path.Join(f.Workspace, ".worktrees")));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/worktree")]
    [InlineData("  /WORKTREE  new demo")]
    [InlineData("/q /worktree new demo")]
    [InlineData("/queue edit 1 /worktree new demo")]
    [InlineData("/steer /worktree audit")]
    public async Task CommandsArePrivateAndNeverBecomeUnattendedPrompts(string line)
    {
        using var f = new CliFixture();
        WorktreeFixture.Create(f.Workspace);
        Assert.True(TerminalEditor.IsPrivateCommand(line));
        foreach (var run in new[]
        {
            await f.RunWith("yes\n", false, "worktree", "new", "demo", "--yes"),
            await f.RunWith("", false, "worktree", "list"),
            await f.Run("chat", "-z", line, "--yes"),
            await f.RunWith(line + "\n", false, "chat", "--yes"),
            await f.RunWith(line + "\n", false, "batch")
        })
        {
            Assert.NotEqual(0, run.Code);
            Assert.DoesNotContain("Allow once?", run.Error);
            Assert.DoesNotContain(f.Workspace, run.Out);
        }
        var redirected = await f.RunWith(line + "\n/quit\n", false, "chat", "--interactive", "--yes");
        Assert.DoesNotContain("Allow once?", redirected.Error);
        Assert.False(Directory.Exists(Path.Join(f.Workspace, ".worktrees")));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task GatewayHasNoAccessToLocalRegistry()
    {
        using var f = new CliFixture();
        WorktreeFixture.Create(f.Workspace);
        var result = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/worktree list\n/worktree new demo\n/q /worktree audit\n/s /worktree prune --dry-run\n/exit\n");
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(4, result.Error.Split("Use worktree in a private local terminal").Length - 1);
        Assert.DoesNotContain(f.Workspace, result.Out + result.Error);
        Assert.DoesNotContain("Allow once?", result.Error);
        Assert.False(Directory.Exists(Path.Join(f.Workspace, ".worktrees")));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RetryQueueAndSharedChatsHaveNoLocalAuthority()
    {
        using var f = new CliFixture();
        WorktreeFixture.Create(f.Workspace);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        const string control = "/worktree new review";
        host.Store.Append(chat.Id, new("user", control));
        host.Store.EnqueueInput(chat.Id, control, []);
        var result = await f.RunWith("/retry\n/q drain\n/quit\n", true, "chat", "-r", chat.Id, "--yes");
        Assert.Contains("Use worktree in a private local terminal", result.Error);
        Assert.DoesNotContain("Allow once?", result.Error);
        Assert.Equal(chat.Id, Assert.Single(host.Store.List()).Id);
        Assert.Equal(control, Assert.Single(host.Store.QueuedInputs(chat.Id)).Text);
        var shared = host.Store.Create("Shared", f.Workspace, apiManaged: true);
        var denied = await f.RunWith("/worktree list\n/worktree new demo\n/quit\n", true, "chat", "-r", shared.Id);
        Assert.DoesNotContain("Worktree registry", denied.Out);
        Assert.DoesNotContain("Allow once?", denied.Error);
        Assert.Empty(host.Store.Messages(shared.Id));
        Assert.False(Directory.Exists(Path.Join(f.Workspace, ".worktrees")));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("read-only", true)]
    [InlineData("chat-only", false)]
    [InlineData("disabled", false)]
    [InlineData("unselected", false)]
    [InlineData("pause", true)]
    public async Task EffectiveAndSavedAccessBothApply(string state, bool canInspect)
    {
        using var f = new CliFixture();
        WorktreeFixture.Create(f.Workspace);
        switch (state)
        {
            case "read-only": f.Profile.Save(f.Profile.Load() with { Access = AccessMode.ReadOnly }); break;
            case "chat-only": f.Profile.Save(f.Profile.Load() with { Access = AccessMode.Chat }); break;
            case "disabled": f.Profile.Save(f.Profile.Load() with { DisabledToolsets = Toolset.Files }); break;
            case "unselected": f.Profile.Save(f.Profile.Load() with { Workspace = null }); break;
            case "pause": new DispatchPause(f.Profile).Engage("private reason"); break;
        }
        var create = await f.RunWith("y\n", true, "worktree", "new", "demo", "--access", "ask", "--yes");
        Assert.NotEqual(0, create.Code);
        Assert.DoesNotContain("Allow once?", create.Error);
        Assert.DoesNotContain("private reason", create.Error);
        var list = await f.RunWith("", true, "worktree", "list");
        Assert.Equal(canInspect, list.Code == 0);
        Assert.Equal(canInspect, list.Out.Contains("Verified"));
        Assert.False(Directory.Exists(Path.Join(f.Workspace, ".worktrees")));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task TemporaryReadOnlyCannotCreateDespiteSavedAsk()
    {
        using var f = new CliFixture();
        WorktreeFixture.Create(f.Workspace);
        var create = await f.RunWith("y\n", true, "worktree", "new", "demo", "--read-only", "--yes");
        Assert.NotEqual(0, create.Code);
        Assert.DoesNotContain("Allow once?", create.Error);
        Assert.False(Directory.Exists(Path.Join(f.Workspace, ".worktrees")));
        Assert.Empty(f.Requests);
    }
}
