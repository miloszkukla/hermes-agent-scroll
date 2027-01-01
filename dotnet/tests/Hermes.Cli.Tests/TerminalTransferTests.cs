namespace Hermes.Cli.Tests;

public sealed class TerminalTransferTests
{
    [Theory]
    [InlineData("/sethome")]
    [InlineData("  /SET-HOME status")]
    [InlineData("/handoff")]
    [InlineData("/handoff status")]
    public async Task PrivateStatusExplainsBothApprovalsWithoutStartingAChat(string command)
    {
        using var f = new CliFixture();
        var run = await f.RunWith(command + "\n/quit\n", true, "chat");
        Assert.True(run.Code == 0, run.Error);
        Assert.Contains("Private Telegram handoff", run.Error);
        Assert.Contains("authorized private Telegram chat", run.Error);
        Assert.Contains("No continuation note", run.Error);
        Assert.Contains("Scheduled reports", run.Error);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/topic title")]
    [InlineData("/sethome 41")]
    [InlineData("/set-home approve 41")]
    [InlineData("/sethome approve 0000000000000000000000000000000G")]
    [InlineData("/sethome approve 00000000000000000000000000000000 secret-token")]
    [InlineData("/handoff telegram secret-token")]
    [InlineData("/handoff pull")]
    [InlineData("/handoff accept secret-token")]
    public async Task RefusesDirectAddressesAndInlineMessagesWithoutEchoingTheArgument(string command)
    {
        using var f = new CliFixture();
        var run = await f.RunWith(command + "\n/quit\n", true, "chat", "--yes");
        Assert.Contains("/sethome [approve ID|revoke]", run.Error);
        Assert.DoesNotContain("secret-token", run.Error + run.Out);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/handoff telegram", "Open the source chat")]
    [InlineData("/handoff cancel", "No continuation note")]
    [InlineData("/sethome revoke", "authorized private Telegram chat")]
    [InlineData("/sethome approve 00000000000000000000000000000000", "no longer available")]
    public async Task MissingSourceOrDestinationDoesNotReadFollowupInput(string command, string reason)
    {
        using var f = new CliFixture();
        var run = await f.RunWith(command + "\nRegular question\n/quit\n", true, "chat", "--yes");
        Assert.Contains(reason, run.Error);
        Assert.DoesNotContain("Allow once?", run.Error);
        var request = Assert.Single(f.Requests);
        Assert.Equal("Regular question", request.Messages.Last(m => m.Role == "user").Content);
    }

    [Theory]
    [InlineData("/sethome approve 00000000000000000000000000000000")]
    [InlineData("/handoff telegram")]
    [InlineData("/topic")]
    [InlineData("/q /SET-HOME")]
    [InlineData("/queue edit 1 /handoff status")]
    [InlineData("/steer /sethome revoke")]
    public async Task TransferCommandsStayOutOfHistoryAndUnattendedPrompts(string line)
    {
        using var f = new CliFixture();
        Assert.True(TerminalEditor.IsPrivateCommand(line));
        foreach (var run in new[]
        {
            await f.Run("chat", "-z", line, "--yes"),
            await f.RunWith(line + "\n", false, "chat", "--yes"),
            await f.RunWith(line + "\n", false, "batch")
        })
        {
            Assert.NotEqual(0, run.Code);
            Assert.DoesNotContain("Allow once?", run.Error);
            Assert.DoesNotContain("Private Telegram handoff", run.Error);
        }
        var redirected = await f.RunWith(line + "\n/quit\n", false, "chat", "--interactive", "--yes");
        Assert.DoesNotContain("Allow once?", redirected.Error);
        Assert.DoesNotContain("Private Telegram handoff", redirected.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ConnectedChatCannotReviewOrEnqueueAPrivateDestination()
    {
        using var f = new CliFixture();
        var run = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/sethome\n/handoff telegram\n/q /handoff status\n/s /set-home revoke\n/topic\n/exit\n");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(5, run.Error.Split("at an idle private terminal").Length - 1);
        Assert.DoesNotContain("Private Telegram handoff", run.Error);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.Empty(f.Requests);
    }
}
