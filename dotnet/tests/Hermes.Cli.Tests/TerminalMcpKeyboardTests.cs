using static Hermes.Cli.Tests.TerminalMcpFixture;

namespace Hermes.Cli.Tests;

public sealed class TerminalMcpKeyboardTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(11)]
    [InlineData(21)]
    [InlineData(33)]
    public async Task SplitPasteCannotLeakFromPolicyReviewIntoTheNextChatPrompt(int cut)
    {
        const string input = "\u001b[200~should-never-send\r/mcp manage\r\u001b[201~";
        using var fixture = new TerminalMcpFixture { Tail = input[..cut], Answer = (_, _) => "" };
        var result = await fixture.RunAsync(["2", "1"], [Manage, input[cut..]]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("declined", result.Out);
        Assert.Contains("Paste ignored", result.Error);
        Assert.DoesNotContain("should-never-send", result.Out + result.Error);
        Assert.Equal(1, fixture.Opened);
        Assert.Equal(1, fixture.Disposed);
        Assert.Null(fixture.Enabled);
        Assert.Empty(fixture.Home.Requests);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task InterruptedClosingMarkerCannotRevealAnEmbeddedCommand(int remaining)
    {
        const string input = "\u001b[200~\r/mcp manage\r\u001b[201~";
        using var fixture = new TerminalMcpFixture { Tail = input[..^remaining], Answer = (_, _) => "" };
        var result = await fixture.RunAsync(["2", "1"], [Manage, input[^remaining..]]);
        Assert.Contains("Paste ignored", result.Error);
        Assert.Equal(1, fixture.Opened);
        Assert.Empty(fixture.Home.Requests);
    }

    [Fact]
    public async Task ThePickerCannotTakeOwnershipWhileTheEditorHasAPendingRead()
    {
        using var writer = new StringWriter();
        var keys = new TerminalPaste(() => new('a', ConsoleKey.A, false, false, false), () => false);
        using var editor = new TerminalEditor(writer, [], keys);
        Assert.Same(keys, editor.ReviewKeys);
        await editor.PendingKey.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Throws<InvalidOperationException>(() => editor.ReviewKeys);
        await editor.NextKeyAsync(TestContext.Current.CancellationToken);
        Assert.Same(keys, editor.ReviewKeys);
    }

    [Fact]
    public async Task ReturningEarlyFromTheOwnerCancelsAndClosesAnOutstandingApproval()
    {
        using var fixture = new TerminalMcpFixture { Fault = "abandon", Answer = (_, _) => "wait" };
        var result = await fixture.RunAsync(["2", "1"], [Manage, "/mcp status"]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(3, fixture.Screens.Count);
        Assert.Contains("management stopped", result.Error);
        Assert.Contains("MCP group", result.Out);
        Assert.Equal(1, fixture.Disposed);
        var pending = Assert.IsAssignableFrom<Task<bool>>(fixture.Abandoned);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Null(fixture.Enabled);
        Assert.Empty(fixture.Home.Requests);
    }
}
