using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class TerminalBrowserTests
{
    private static void Configure(CliFixture f)
    {
        f.Profile.Save(f.Profile.Load() with { Access = AccessMode.Ask, DisabledToolsets = Toolset.Mcp });
        File.WriteAllText(Path.Combine(f.Profile.Home, "web.json"),
            """{"enabled":true,"browser_enabled":true,"search_backend":"none"}""");
    }

    [Fact]
    public async Task ReaderFollowsTheFirstPrivateTurnAndDisconnectsOnANewChat()
    {
        using var f = new CliFixture();
        Configure(f);
        var run = await f.RunWith("/browser\n/browser connect\ny\none\n/browser status\ntwo\n/new\n/browser\n/exit\n", true, "chat");
        Assert.True(run.Code == 0, run.Error);
        Assert.Contains("browser_connect", run.Error);
        Assert.Contains("stored-model", run.Error);
        Assert.Contains("[reader] you", run.Error);
        Assert.Equal(2, run.Error.Split("Public reader connected").Length - 1);
        Assert.Equal(2, run.Error.Split("Public reader disconnected").Length - 1);
        Assert.DoesNotContain(f.ApiKey, run.Error);
        Assert.Equal(2, f.Requests.Count);
        Assert.All(f.Requests, request => Assert.Contains(request.Tools, t => t.Name == "browser_navigate"));
        Assert.Equal(["one", "two"], f.Requests.Last().Messages.Where(m => m.Role == "user").Select(m => m.Content));
    }

    [Fact]
    public async Task BrowserNeedsNormalProcessingAndCannotSilentlyClearReasoning()
    {
        using var f = new CliFixture();
        Configure(f);
        var run = await f.RunWith("/reasoning high\ny\n/browser connect\nneeds effort\n/reasoning reset\n" +
            "/browser connect\ny\nread page\n/browser disconnect\n/exit\n", true, "chat");
        Assert.Equal(0, run.Code);
        Assert.Contains("Use /reasoning reset before connecting", run.Error);
        Assert.Equal(1, run.Error.Split("browser_connect").Length - 1);
        Assert.Equal(["high", null], f.Requests.Select(r => r.Options.ReasoningEffort));
        Assert.Equal(["needs effort", "read page"], f.Requests.Select(r => r.Messages[^1].Content));
    }

    [Fact]
    public async Task StatusAndDeclineDoNotCreateOrSendMessages()
    {
        using var f = new CliFixture();
        Configure(f);
        var run = await f.RunWith("/browser connect\nn\n/browser status\n/browser disconnect\n/exit\n", true, "chat");
        Assert.Contains("Reader connection declined", run.Error);
        Assert.DoesNotContain("[reader]", run.Error);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Theory]
    [InlineData("/fast on")]
    [InlineData("/reasoning high")]
    [InlineData("/tools disable web")]
    [InlineData("/reload mcp")]
    [InlineData("/busy interrupt")]
    [InlineData("/model other-model")]
    [InlineData("/live share")]
    [InlineData("/attach a.png")]
    [InlineData("/goal issue")]
    [InlineData("/q add task")]
    [InlineData("/steer task")]
    [InlineData("/save")]
    [InlineData("/draft")]
    [InlineData("please see @file:README.md")]
    public async Task OtherWorkRequiresExplicitDisconnect(string text)
    {
        using var f = new CliFixture();
        Configure(f);
        var run = await f.RunWith($"/browser connect\ny\n{text}\n/browser disconnect\nordinary\n/exit\n", true, "chat");
        Assert.Contains("Use /browser disconnect before other work", run.Error);
        Assert.Contains("Public reader disconnected", run.Error);
        Assert.Equal("ordinary", Assert.Single(f.Requests).Messages.Last(m => m.Role == "user").Content);
    }

    [Theory]
    [InlineData("/browser")]
    [InlineData("/BROWSER connect")]
    [InlineData("/browser connect http://untrusted.invalid")]
    [InlineData("/q add /browser disconnect")]
    [InlineData("/q edit 1 /browser status")]
    [InlineData("/s /browser connect")]
    public async Task UnattendedInputCannotInvokeTheReaderOrReachTheModel(string command)
    {
        using var f = new CliFixture();
        Configure(f);
        Assert.True(TerminalEditor.IsPrivateCommand(command));
        Assert.NotEqual(0, (await f.Run("chat", "-z", command, "--yes")).Code);
        Assert.NotEqual(0, (await f.RunWith(command + "\n", false, "batch")).Code);
        var run = await f.RunWith(command + "\n/quit\n", true, "chat", "--yes");
        Assert.DoesNotContain("browser_connect", run.Error);
        Assert.DoesNotContain("untrusted.invalid", run.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RemoteOwnerCannotReceiveReaderCommands()
    {
        using var f = new CliFixture();
        Configure(f);
        var run = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/browser\n/browser connect\n/q /browser status\n/steer /browser disconnect\n/exit\n");
        Assert.Equal(0, run.Code);
        Assert.Equal(4, run.Error.Split("Type /browser at an attended private terminal").Length - 1);
        Assert.DoesNotContain("browser_connect", run.Error);
        Assert.Empty(f.Requests);
    }
}
