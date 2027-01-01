using Hermes.Application;
using static Hermes.Cli.Tests.TerminalMcpFixture;

namespace Hermes.Cli.Tests;

public sealed class TerminalMcpScopeTests
{
    private const string Hint = "Use tool controls directly in an idle private chat";

    [Theory]
    [InlineData("accept")]
    [InlineData("decline")]
    [InlineData("stale")]
    [InlineData("queued")]
    public async Task IsolatedProfileWritesOnlyTheReviewedFlagWithAnUnchangedClaim(string mode)
    {
        using var fixture = new TerminalMcpFixture();
        using var host = new AgentHost(fixture.Home.Profile, fixture.Home.CreateProvider);
        fixture.TestHost = host;
        var id = host.CreateInteractiveChat(workspace: fixture.Home.Workspace).Id;
        const string command = "nonexistent-synthetic-picker-command";
        const string config = """
            { "enabled": true, "mcp_servers": {
                "offline": { "enabled": false, "command": "nonexistent-synthetic-picker-command" }
            } }
            """;
        string file = Path.Join(fixture.Home.Profile.Home, "mcp.json");
        Profile.WriteAtomic(file, config);
        if (mode == "queued") host.Store.EnqueueInput(id, "ordinary prompt", []);
        bool claimed = false;
        fixture.Answer = (_, answer) =>
        {
            claimed = host.ChatInUse(id);
            if (mode == "stale") Profile.WriteAtomic(file, config + " ");
            return mode == "decline" ? "" : answer;
        };
        var result = await fixture.RunAsync(["1", "1"], args: ["--resume", id]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(mode != "queued", claimed);
        Assert.Equal(mode == "queued" ? 0 : 1, fixture.Decisions);
        Assert.False(host.ChatInUse(id));
        Assert.Empty(host.Store.Messages(id));
        var actual = File.ReadAllText(file);
        Assert.Equal(mode switch
        {
            "accept" => config.Replace("false", "true", StringComparison.Ordinal),
            "stale" => config + " ",
            _ => config
        }, actual);
        Assert.DoesNotContain(command, result.Error + result.Out + string.Join('\n', fixture.Screens));
        Assert.Empty(fixture.Home.Requests);
    }

    [Theory]
    [InlineData("--yes")]
    [InlineData("--access", "read-only")]
    [InlineData("--access", "chat")]
    [InlineData("--query", Manage)]
    [InlineData("--json")]
    [InlineData("--format", "stream-json")]
    [InlineData("--quiet")]
    public async Task ScriptedMachineAndRestrictedModesNeverOpenThePicker(params string[] args)
    {
        using var fixture = new TerminalMcpFixture();
        await fixture.RunAsync(["1", "1", "1"], args: args);
        Assert.Equal(0, fixture.Opened);
        Assert.Empty(fixture.Screens);
        Assert.Empty(fixture.Home.Requests);
    }

    [Theory]
    [InlineData("/mcp manage notes")]
    [InlineData("/mcp manage --yes")]
    [InlineData("/mcp\tmanage")]
    [InlineData("/q /mcp manage")]
    [InlineData("/s /mcp manage")]
    [InlineData("/q edit 1 /MCP manage")]
    [InlineData("/steer /MCP manage")]
    public async Task NoInlineServerOrIndirectCommandCanStartTheManager(string line)
    {
        using var fixture = new TerminalMcpFixture();
        await fixture.RunAsync(["1", "1", "1"], [line]);
        Assert.Equal(0, fixture.Opened);
        Assert.Empty(fixture.Home.Requests);
    }

    [Fact]
    public async Task PastedAndRestoredCommandsAreNeverExecuted()
    {
        using var fixture = new TerminalMcpFixture();
        var result = await fixture.RunAsync([], ["\u001b[200~" + Manage + "\u001b[201~", ""]);
        Assert.Contains(Hint, result.Error);
        Assert.Equal(0, fixture.Opened);
        Assert.Empty(fixture.Home.Requests);
        Assert.True(TerminalEditor.IsPrivateCommand(Manage));
    }

    [Fact]
    public async Task ReplaysAndQueuedCopiesStayPrivateEvenWithARealSavedCommand()
    {
        using var fixture = new TerminalMcpFixture();
        using var host = new AgentHost(fixture.Home.Profile, fixture.Home.CreateProvider);
        var id = host.CreateInteractiveChat(workspace: fixture.Home.Workspace).Id;
        host.Store.Append(id, new("user", Manage));
        host.Store.EnqueueInput(id, Manage, []);
        var result = await fixture.RunAsync([], ["/retry", "/q drain"], ["-r", id]);
        Assert.Equal(2, result.Error.Split(Hint).Length - 1);
        Assert.Equal(0, fixture.Opened);
        Assert.Equal(Manage, Assert.Single(host.Store.QueuedInputs(id)).Text);
        Assert.Single(host.Store.Messages(id));
        Assert.Empty(fixture.Home.Requests);
    }

    [Fact]
    public async Task ResumedPrivateOwnerPassesTheExactIdentityAndDoesNotAppendAMessage()
    {
        using var fixture = new TerminalMcpFixture();
        using var host = new AgentHost(fixture.Home.Profile, fixture.Home.CreateProvider);
        var id = host.CreateInteractiveChat(workspace: fixture.Home.Workspace).Id;
        var result = await fixture.RunAsync([""], args: ["--resume", id]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(id, fixture.Session);
        Assert.Equal(fixture.Home.Workspace, fixture.Workspace);
        Assert.Empty(host.Store.Messages(id));
        Assert.Equal(1, fixture.Disposed);
        Assert.Empty(fixture.Home.Requests);
    }

    [Fact]
    public async Task AttachedDraftPreventsAnOfflineOrOnlinePicker()
    {
        using var fixture = new TerminalMcpFixture();
        string file = Path.Combine(fixture.Home.Workspace, "note.md");
        File.WriteAllText(file, "synthetic file");
        var result = await fixture.RunAsync([], args: ["--attach", file]);
        Assert.Contains(Hint, result.Error);
        Assert.Equal(0, fixture.Opened);
        Assert.Empty(fixture.Home.Requests);
    }

    [Fact]
    public async Task RedirectsBackgroundInputAndGatewayDoNotOpenOrForwardTheCommand()
    {
        using var fixture = new TerminalMcpFixture { Foreground = false };
        var unavailable = await fixture.RunAsync([]);
        Assert.Contains(Hint, unavailable.Error);
        Assert.Equal(0, fixture.Opened);
        var client = fixture.Home;
        foreach (var run in new[]
        {
            await client.Run("chat", "-z", Manage),
            await client.RunWith(Manage + "\n", false, "chat"),
            await client.RunWith(Manage + "\n", false, "batch"),
            await client.RunWith(Manage + "\n/quit\n", false, "chat", "--interactive"),
            await client.RunWith(Manage + "\n/quit\n", true, "chat")
        })
        {
            Assert.DoesNotContain("Server number", run.Error);
            Assert.DoesNotContain("Type MCP", run.Error);
        }
        var remote = await GatewayTerminalFixture.Run(client, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: Manage + "\n/exit\n");
        Assert.Contains(Hint, remote.Error);
        Assert.Empty(client.Requests);
    }
}
