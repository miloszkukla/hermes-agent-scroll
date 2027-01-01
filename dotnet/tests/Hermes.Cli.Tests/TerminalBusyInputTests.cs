using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class TerminalBusyInputTests
{
    [Fact]
    public async Task PrivateChoiceIsExplicitAndSurvivesOnlyWithinTheSelectedProfile()
    {
        using var f = new CliFixture();
        var run = await f.RunWith("/busy\n/busy queue\n/busy steer\n/busy interrupt\n/busy invalid\n/quit\n", true, "chat");
        Assert.Equal(0, run.Code);
        Assert.Contains("Default controls only", run.Error);
        Assert.Contains("Queue a new turn", run.Error);
        Assert.Contains("Steer the current turn", run.Error);
        Assert.Contains("Interrupt this turn", run.Error);
        Assert.Contains(BusyInputSettings.Usage, run.Error);
        using var fresh = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal(BusyInputMode.Interrupt, fresh.BusyInput.Current);
        var status = await f.RunWith("/busy status\n/busy default\n/exit\n", true, "chat");
        Assert.Contains("Interrupt this turn", status.Error);
        Assert.Contains("Default controls only", status.Error);
        using var reopened = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal(BusyInputMode.Default, reopened.BusyInput.Current);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/busy interrupt")]
    [InlineData("/q /busy queue")]
    [InlineData("/steer /busy steer")]
    [InlineData("/queue edit 1 /busy status")]
    public async Task NeverForwardsToAPromptOrAppliesFromARedirectedCommand(string line)
    {
        using var f = new CliFixture();
        Assert.True(TerminalEditor.IsPrivateCommand(line));
        Assert.NotEqual(0, (await f.Run("chat", "-z", line)).Code);
        Assert.NotEqual(0, (await f.RunWith(line + "\n", false, "batch")).Code);
        await f.RunWith(line + "\n/quit\n", false, "chat", "--interactive", "--yes");
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal(BusyInputMode.Default, host.BusyInput.Current);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ConnectedChatCannotChangePrivateInput()
    {
        using var f = new CliFixture();
        var run = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/busy queue\n/q /busy interrupt\n/steer /busy status\n/exit\n");
        Assert.Equal(0, run.Code);
        Assert.Equal(3, run.Error.Split(BusyInputSettings.PrivateOnly).Length - 1);
        Assert.Empty(f.Requests);
    }
}
