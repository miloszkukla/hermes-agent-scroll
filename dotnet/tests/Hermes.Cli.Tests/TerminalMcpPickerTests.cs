using Hermes.Application;
using Hermes.Mcp;
using static Hermes.Cli.Tests.TerminalMcpFixture;

namespace Hermes.Cli.Tests;

public sealed class TerminalMcpPickerTests
{
    [Fact]
    public async Task PrivateBlankChatInspectsOneServerAndSavesTheExactCaseSensitiveSubset()
    {
        using var fixture = new TerminalMcpFixture { StaleInput = "2\r1\ryes\r" };
        var before = fixture.Home.Profile.Load();
        var result = await fixture.RunAsync(["1", "1", "4,2,3"]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(1, fixture.Opened);
        Assert.Equal(1, fixture.Disposed);
        Assert.Null(fixture.Session);
        Assert.Equal(fixture.Home.Workspace, fixture.Workspace);
        Assert.Equal(["probe notes", "select notes"], fixture.Calls);
        Assert.Equal(["mcp_connect", "mcp_policy"], fixture.Approved);
        Assert.Equal(["search", "list_resources", "read_resource"], fixture.Selected);
        Assert.False(fixture.Current!());
        Assert.Contains("settings saved for future turns", result.Out);
        Assert.Equal(5, fixture.Screens.Count);
        Assert.Contains("notes   local   on   3 selected", fixture.Screens[0]);
        Assert.Contains("quiet   HTTP   off   0 selected", fixture.Screens[0]);
        Assert.Contains("remote   HTTP   on   configured filters", fixture.Screens[0]);
        Assert.Contains(Launch, fixture.Screens[2]);
        Assert.Contains(HeaderName, fixture.Screens[2]);
        Assert.Contains("[x]   Search", fixture.Screens[3]);
        Assert.Contains("[ ]   search", fixture.Screens[3]);
        Assert.Contains("needs 3 (list_resources)", fixture.Screens[3]);
        Assert.Contains("Unavailable previous selections   1", fixture.Screens[3]);
        Assert.Contains("Selected   search,list_resources,read_resource", fixture.Screens[4]);
        Assert.DoesNotContain(Launch, result.Out + result.Error);
        Assert.DoesNotContain(HeaderName, result.Out + result.Error);
        Assert.Single(fixture.Screens, screen => screen.Contains(Launch, StringComparison.Ordinal));
        Assert.Empty(fixture.Home.Requests);
        Assert.Equal(before, fixture.Home.Profile.Load());
        using var host = new AgentHost(fixture.Home.Profile, fixture.Home.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Theory]
    [InlineData("1", "2", false, "notes")]
    [InlineData("2", "1", true, "quiet")]
    [InlineData("3", "2", false, "remote")]
    public async Task DirectServerChangesHaveOnlyAPolicyReview(string server, string action, bool enabled, string name)
    {
        using var fixture = new TerminalMcpFixture();
        var result = await fixture.RunAsync([server, action]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal("state " + name, Assert.Single(fixture.Calls));
        Assert.Equal("mcp_policy", Assert.Single(fixture.Approved));
        Assert.Equal(enabled, fixture.Enabled);
        Assert.Null(fixture.Selected);
        Assert.DoesNotContain(Launch, string.Join('\n', fixture.Screens));
        Assert.Empty(fixture.Home.Requests);
        Assert.Equal(1, fixture.Disposed);
    }

    [Fact]
    public async Task InventoryAndSimpleCommandsStayOffline()
    {
        using var fixture = new TerminalMcpFixture();
        var result = await fixture.RunAsync([""], ["/mcp", "/mcp status", "/mcp list", "/reload mcp", "/reload-mcp", Manage]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(1, fixture.Opened);
        Assert.Single(fixture.Screens);
        Assert.Empty(fixture.Calls);
        Assert.Empty(fixture.Home.Requests);
        Assert.Equal(1, fixture.Disposed);
        Assert.Contains("Listing is offline", fixture.Screens[0]);
        Assert.DoesNotContain(Launch, result.Out + result.Error + fixture.Screens[0]);
    }

    [Theory]
    [InlineData("global")]
    [InlineData("group")]
    [InlineData("empty")]
    public async Task DisabledOrUnconfiguredPolicyAllowsNoActions(string state)
    {
        var overview = new McpOverview(state != "global", state == "empty" ? [] :
            [new("quiet", true, false, 0, false, false)]);
        using var fixture = new TerminalMcpFixture { GroupEnabled = state != "group", Inventory = overview };
        var result = await fixture.RunAsync(["1", "1"]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains(state == "empty" ? "No MCP servers" : "disabled", result.Out);
        Assert.Empty(fixture.Screens);
        Assert.Empty(fixture.Calls);
        Assert.Equal(1, fixture.Disposed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitZeroCanSaveAnEmptyMaskOnlyWithAnEligibleListing(bool empty)
    {
        var catalog = new McpToolList(empty ? [] : [new("item", true)], 2);
        using var fixture = new TerminalMcpFixture { Catalog = catalog };
        var result = await fixture.RunAsync(["1", "1", "0"]);
        Assert.True(result.Code == 0, result.Error);
        if (empty)
        {
            Assert.Contains("No eligible tools", result.Out);
            Assert.Equal(1, fixture.Decisions);
            Assert.Null(fixture.Selected);
            Assert.Equal(2, fixture.Choices);
        }
        else
        {
            Assert.NotNull(fixture.Selected);
            Assert.Empty(fixture.Selected);
            Assert.Equal(2, fixture.Decisions);
            Assert.Contains("Future additions stay off", fixture.Screens[3]);
        }
    }

    [Theory]
    [InlineData("4")]
    [InlineData("1,2,4")]
    public async Task ADependentToolNeverSilentlyEnablesItsListOperation(string selection)
    {
        using var fixture = new TerminalMcpFixture();
        var result = await fixture.RunAsync(["1", "1", selection]);
        Assert.Contains("list operation was omitted", result.Out);
        Assert.Equal("probe notes", Assert.Single(fixture.Calls));
        Assert.Equal("mcp_connect", Assert.Single(fixture.Approved));
        Assert.Null(fixture.Selected);
    }

    [Theory]
    [InlineData("1", "", "")]
    [InlineData("2", "2", "")]
    [InlineData("notes", "1", "")]
    [InlineData("01", "2", "")]
    [InlineData("0", "1", "")]
    [InlineData("1", "1", "")]
    [InlineData("1", "1", "1,1")]
    [InlineData("1", "1", "2, 3")]
    [InlineData("1", "1", "0,1")]
    [InlineData("1", "1", "1,")]
    [InlineData("1", "1", "5")]
    [InlineData("1", "1", "all")]
    [InlineData("1", "1", "none")]
    [InlineData("1", "1", "002")]
    [InlineData("1", "1", "۲")]
    [InlineData("1", "1", "\u001b[200~1,3\u001b[201~")]
    public async Task InvalidOrCancelledNumbersNeverRequestASave(string server, string action, string tools)
    {
        using var fixture = new TerminalMcpFixture();
        var result = await fixture.RunAsync([server, action, tools]);
        Assert.True(result.Code == 0, result.Error);
        Assert.DoesNotContain("mcp_policy", fixture.Approved);
        Assert.Null(fixture.Enabled);
        Assert.Null(fixture.Selected);
        Assert.Empty(fixture.Home.Requests);
        Assert.Equal(1, fixture.Disposed);
    }

    [Fact]
    public void FullNinetySixItemSelectionPreservesEveryIndex()
    {
        string text = string.Join(',', Enumerable.Range(1, 96));
        Assert.Equal(Enumerable.Range(0, 96), TerminalMcpScreen.Parse(text, 96, true));
    }
}
