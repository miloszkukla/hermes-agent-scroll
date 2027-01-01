using Hermes.Application;
using Hermes.Core;
using Hermes.Mcp;
using static Hermes.Cli.Tests.TerminalMcpFixture;

namespace Hermes.Cli.Tests;

public sealed class TerminalMcpSafetyTests
{
    [Fact]
    public async Task RecoveryNoticeIdentifiesTheWriterOwnedTemporaryFile()
    {
        using var fixture = new TerminalMcpFixture { Fault = "recovery" };
        var result = await fixture.RunAsync(["2", "1"]);
        Assert.Contains("Check mcp.json and " + Recovery, result.Error);
        Assert.DoesNotContain("settings saved", result.Out);
        Assert.Null(fixture.Enabled);
        Assert.Equal(1, fixture.Disposed);
    }

    [Theory]
    [InlineData("decline-first")]
    [InlineData("decline-second")]
    [InlineData("implicit")]
    [InlineData("replay")]
    [InlineData("paste-first")]
    [InlineData("paste-second")]
    [InlineData("mistyped")]
    public async Task EachActionRequiresItsOwnNewTypedDecision(string mode)
    {
        string prior = "";
        using var fixture = new TerminalMcpFixture
        {
            Answer = (i, code) =>
            {
                if (i == 1) prior = code;
                return mode switch
                {
                    "decline-first" when i == 1 => "",
                    "decline-second" when i == 2 => "",
                    "paste-first" when i == 1 => "\u001b[200~" + code + "\u001b[201~",
                    "paste-second" when i == 2 => "\u001b[200~" + code + "\u001b[201~",
                    "replay" when i == 2 => prior,
                    "implicit" => "yes",
                    "mistyped" => Hidden,
                    _ => code
                };
            }
        };
        var result = await fixture.RunAsync(["1", "1", "1"]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("declined", result.Out);
        Assert.DoesNotContain("mcp_policy", fixture.Approved);
        Assert.Null(fixture.Selected);
        Assert.Equal(1, fixture.Disposed);
        Assert.DoesNotContain(Hidden, result.Error + result.Out);
        Assert.Empty(fixture.Home.Requests);
    }

    [Fact]
    public async Task NoOpPreservesAnExplicitSelectionButFirstMaskStillNeedsApproval()
    {
        foreach (bool previous in new[] { true, false })
        {
            var server = new McpServerInfo("notes", true, true, previous ? 1 : null, false, false);
            using var fixture = new TerminalMcpFixture
            {
                Inventory = new(true, [server]), Catalog = new([new("one", true)], 0)
            };
            var result = await fixture.RunAsync(["1", "1", "1"]);
            Assert.Equal(previous ? 1 : 2, fixture.Decisions);
            Assert.Contains(previous ? "unchanged" : "saved for future", result.Out);
        }
    }

    [Fact]
    public async Task CompleteReviewsPageLongAliasesAndAllToolRows()
    {
        string server = new('s', 256);
        string tool = new('t', 256);
        var tools = Enumerable.Range(1, 96).Select(i => new McpToolInfo(i == 1 ? tool : "tool" + i, true));
        using var fixture = new TerminalMcpFixture
        {
            Inventory = new(true, [new(server, true, true, null, false, false)]),
            Catalog = new(tools.ToArray(), 0), Size = (76, 17), Fault = "long"
        };
        var result = await fixture.RunAsync(["1", "1", "1,96"]);
        Assert.True(result.Code == 0, result.Error);
        Assert.True(fixture.Pages > 15);
        Assert.Equal(2, fixture.Decisions);
        Assert.Contains("Review item 80", fixture.Screens[2]);
        Assert.Contains("96   [x]   tool96", fixture.Screens[3]);
        Assert.Contains("Review item 80", fixture.Screens[4]);
        Assert.Equal([tool, "tool96"], fixture.Selected);
    }

    [Theory]
    [InlineData("open")]
    [InlineData("profile")]
    [InlineData("mismatch")]
    [InlineData("hidden")]
    [InlineData("oversized")]
    [InlineData("lines")]
    [InlineData("wrong")]
    [InlineData("twice")]
    [InlineData("skip")]
    [InlineData("failure")]
    public async Task UnsafeMetadataAndServerErrorsNeverReachTheTerminal(string fault)
    {
        using var fixture = new TerminalMcpFixture { Fault = fault };
        var result = await fixture.RunAsync(["1", "1", "1"]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("management stopped", result.Error);
        Assert.DoesNotContain(Hidden, result.Error + result.Out + string.Join('\n', fixture.Screens));
        Assert.DoesNotContain(Launch, result.Error + result.Out);
        Assert.Null(fixture.Selected);
        Assert.Equal(fault == "open" ? 0 : 1, fixture.Disposed);
        Assert.Empty(fixture.Home.Requests);
    }

    [Theory]
    [InlineData("tools")]
    [InlineData("duplicate")]
    [InlineData("count")]
    [InlineData("dependency")]
    [InlineData("circular")]
    [InlineData("alias")]
    [InlineData("limit")]
    [InlineData("url")]
    public async Task UnexpectedInventoryAndToolNamesAreNotRenderedOrOffered(string fault)
    {
        var tools = fault switch
        {
            "tools" => new[] { new McpToolInfo("bad\n" + Hidden, true) },
            "duplicate" => [new("same", true), new("same", false)],
            "dependency" => [new("get_prompt", true, "not_listed")],
            "circular" => [new("one", true, "two"), new("two", true, "one")],
            "limit" => Enumerable.Range(1, 97).Select(i => new McpToolInfo("tool" + i, true)).ToArray(),
            _ => [new("normal", true)]
        };
        string name = fault switch { "alias" => Hidden + "\u202e", "url" => "https://" + Hidden, _ => "valid" };
        using var fixture = new TerminalMcpFixture
        {
            Inventory = new(true, [new(name, true, true, null, false, false)]),
            Catalog = new(tools, fault == "count" ? -1 : 0)
        };
        var result = await fixture.RunAsync(["1", "1", "1"]);
        Assert.Contains("management stopped", result.Error);
        Assert.DoesNotContain(Hidden, result.Error + result.Out + string.Join('\n', fixture.Screens));
        Assert.Null(fixture.Selected);
        Assert.Equal(1, fixture.Disposed);
    }

    [Theory]
    [InlineData("resize")]
    [InlineData("tiny")]
    [InlineData("choice")]
    [InlineData("approval")]
    [InlineData("blocked")]
    public async Task AClippedChangedOrBackgroundTerminalCannotAnswerOrReplayInput(string issue)
    {
        using var fixture = new TerminalMcpFixture { Fault = issue == "blocked" ? "wait" : null };
        if (issue == "tiny") fixture.Size = (66, 12);
        if (issue == "choice") fixture.WhenChoosing = _ => fixture.Foreground = false;
        if (issue == "blocked") fixture.DuringProbe = () => fixture.Foreground = false;
        fixture.Answer = (i, code) =>
        {
            if (i == 2 && issue == "resize") fixture.Size = (120, 26);
            if (i == 2 && issue == "approval") fixture.Foreground = false;
            return code;
        };
        var result = await fixture.RunAsync(["1", "1", "1"]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("management stopped", result.Error);
        if (!fixture.Foreground) Assert.Contains("Ending chat input", result.Error);
        if (issue == "tiny") Assert.Contains("Enlarge", result.Error);
        Assert.Null(fixture.Selected);
        Assert.Equal(1, fixture.Disposed);
        Assert.Empty(fixture.Home.Requests);
    }

    [Theory]
    [InlineData("decision")]
    [InlineData("discovery")]
    [InlineData("save")]
    public async Task CancellationDisposesTheManagerAndRetiresItsCallbacks(string stage)
    {
        using var fixture = new TerminalMcpFixture();
        if (stage == "discovery") fixture.DuringProbe = fixture.Cancel;
        fixture.Answer = (i, code) =>
        {
            if (stage == "decision" && i == 1 || stage == "save" && i == 2)
            {
                fixture.Cancel();
                return "wait";
            }
            return code;
        };
        var result = await fixture.RunAsync(["1", "1", "1"]);
        Assert.Equal(130, result.Code);
        Assert.Null(fixture.Selected);
        Assert.Equal(1, fixture.Disposed);
        Assert.False(fixture.Current!());
        var review = Assert.IsType<ApprovalHandler>(fixture.Last);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            review(new("mcp_policy", "Confirm?", "ignored"), TestContext.Current.CancellationToken));
        Assert.Empty(fixture.Home.Requests);
    }
}
