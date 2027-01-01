using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class TerminalToolControlTests
{
    private const string Hint = "Use tool controls directly in an idle private chat";
    private const string Review = "Save these tool group permissions to the profile?";

    [Fact]
    public async Task PrivateToolControlsReviewChangesWithoutRestartingTheConversationOrSavingLaunchOptions()
    {
        using var f = new CliFixture();
        f.Profile.Save(f.Profile.Load() with { Vision = true });
        var before = f.Profile.Load();
        const string input = "seed\n/tools disable files terminal\ny\nnext\n/tools enable files\ny\nagain\n/exit\n";
        var run = await f.RunWith(input, true, "chat", "--model", "temporary", "--no-vision", "--no-project-files");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(2, run.Error.Split(Review).Length - 1);
        Assert.Contains("files    enabled → disabled", run.Error);
        Assert.Contains("terminal    enabled → disabled", run.Error);
        Assert.Contains("files    disabled → enabled", run.Error);
        Assert.Equal(3, f.Requests.Count);
        Assert.All(f.Requests, request => Assert.Equal("temporary", request.Options.Model));
        Assert.Contains(f.Requests[0].Tools, tool => tool.Name == "read_file");
        Assert.DoesNotContain(f.Requests[1].Tools, tool => tool.Name is "read_file" or "terminal");
        Assert.Contains(f.Requests[2].Tools, tool => tool.Name == "read_file");
        Assert.DoesNotContain(f.Requests[2].Tools, tool => tool.Name == "terminal");
        var saved = f.Profile.Load();
        Assert.Equal(before with { DisabledToolsets = Toolset.Terminal, LastSession = saved.LastSession }, saved);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var id = Assert.Single(host.Store.List()).Id;
        Assert.Equal(["seed", "next", "again"], host.Store.Messages(id).Where(m => m.Role == "user").Select(m => m.Content));
    }

    [Fact]
    public async Task DeclineAndNoOpKeepSettingsAndDoNotRequestModelWork()
    {
        using var f = new CliFixture();
        var before = f.Profile.Load();
        var run = await f.RunWith("/tools enable files\n/tools disable files\nn\n/quit\n", true, "chat");
        Assert.Equal(1, run.Error.Split(Review).Length - 1);
        Assert.Contains("declined", run.Out);
        Assert.Contains("already have", run.Out);
        Assert.Equal(before, f.Profile.Load());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ToolControlsInspectOfflineWithoutLeakingProfileValuesOrStartingDiscovery()
    {
        using var f = new CliFixture();
        var config = Path.Combine(f.Profile.Home, "mcp.json");
        File.WriteAllText(config, """{"enabled":true,"mcp_servers":{"untrusted":{"command":"private-server","args":["private-argument"]}}}""");
        const string lines = "/tools\n/tools list terminal files\n/toolsets\n/mcp\n/reload\n/reload-mcp\n/reload-skills\n/quit\n";
        var run = await f.RunWith(lines, true, "chat");
        Assert.True(run.Code == 0, run.Error);
        Assert.Contains("read_file", run.Out);
        Assert.Contains("Tool groups", run.Out);
        Assert.Contains("No servers started or contacted", run.Out);
        Assert.Contains("Local inspection only", run.Out);
        Assert.Contains("1 of 1 server entries", run.Out);
        Assert.DoesNotContain("private-server", run.Out + run.Error);
        Assert.DoesNotContain("private-argument", run.Out + run.Error);
        Assert.DoesNotContain("profile-private", run.Out + run.Error);
        Assert.DoesNotContain("mcp_connect", run.Error);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("--read-only")]
    [InlineData("--chat-only")]
    [InlineData("--yes")]
    public async Task ToolControlsCannotExceedLaunchRestrictionsOrUseAutomaticApproval(string option)
    {
        using var f = new CliFixture();
        var saved = f.Profile.Load() with { DisabledToolsets = Toolset.Files };
        f.Profile.Save(saved);
        var run = await f.RunWith("/tools enable files\n/quit\n", true, "chat", option);
        Assert.DoesNotContain(Review, run.Error);
        Assert.Equal(saved, f.Profile.Load());
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/tools disable files")]
    [InlineData("/toolsets")]
    [InlineData("/mcp")]
    [InlineData("/reload mcp")]
    [InlineData("/reload-skills")]
    [InlineData("/q /tools enable files")]
    [InlineData("/q edit 1 /MCP status")]
    [InlineData("/s /reload")]
    public async Task ToolControlsStayOutOfHistoryUnattendedAndConnectedDispatch(string command)
    {
        using var f = new CliFixture();
        var before = f.Profile.Load();
        Assert.True(TerminalEditor.IsPrivateCommand(command));
        foreach (var run in new[]
        {
            await f.Run("chat", "-z", command),
            await f.RunWith(command + "\n", false, "chat"),
            await f.RunWith(command + "\n", false, "batch"),
            await f.RunWith(command + "\n/quit\n", false, "chat", "--interactive"),
        })
        {
            Assert.DoesNotContain(Review, run.Error);
            Assert.DoesNotContain("MCP configuration", run.Out);
        }
        var remote = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: command + "\n/exit\n");
        Assert.Contains(Hint, remote.Error);
        Assert.Equal(before.DisabledToolsets, f.Profile.Load().DisabledToolsets);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ToolControlsAreNeverReplayedFromExistingMessagesOrQueuedCommands()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var id = host.CreateInteractiveChat(workspace: f.Workspace).Id;
        const string command = "/tools disable files";
        host.Store.Append(id, new("user", command));
        host.Store.EnqueueInput(id, command, []);
        var run = await f.RunWith("/retry\n/q drain\n/q /mcp\n/s /toolsets\n/exit\n", true, "chat", "-r", id);
        Assert.Equal(4, run.Error.Split(Hint).Length - 1);
        Assert.DoesNotContain(Review, run.Error);
        Assert.Equal(command, Assert.Single(host.Store.QueuedInputs(id)).Text);
        Assert.Single(host.Store.Messages(id));
        Assert.Empty(f.Requests);
    }
}
