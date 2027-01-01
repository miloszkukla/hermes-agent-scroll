using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class TerminalDiagnosticTests
{
    [Theory]
    [InlineData("/v")]
    [InlineData("/VERSION")]
    [InlineData("/debug")]
    public async Task PrivateReportsStayLocal(string command)
    {
        using var f = new CliFixture();
        var run = await f.RunWith(command + "\n/quit\n", true, "chat");
        Assert.True(run.Code == 0, run.Error);
        Assert.Contains(HermesDiagnostics.VersionDetails, run.Out);
        Assert.Equal(command == "/debug", run.Out.Contains("Tool groups", StringComparison.Ordinal));
        Assert.DoesNotContain(f.Profile.Home, run.Out);
        Assert.Empty(f.Requests);
        var version = await f.Run("--version");
        Assert.Equal($"Hermes .NET {HermesDiagnostics.Version}", version.Out.Trim());
    }

    [Theory]
    [InlineData("/debug upload secret-address", "without arguments")]
    [InlineData("/v secret-address", "without arguments")]
    [InlineData("/q /debug secret-address", "idle prompt")]
    [InlineData("/queue edit 1 /version", "idle prompt")]
    [InlineData("/s /palette secret-address", "idle prompt")]
    [InlineData("/q add /redraw", "idle prompt")]
    public async Task BadArgumentsAndQueuedControlsCannotSendText(string line, string message)
    {
        using var f = new CliFixture();
        var run = await f.RunWith(line + "\n/quit\n", true, "chat");
        Assert.Contains(message, run.Error);
        Assert.DoesNotContain("secret-address", run.Out + run.Error);
        Assert.DoesNotContain(HermesDiagnostics.VersionDetails, run.Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task GatewayDebugNeverExaminesPrivateSettingsOrCallsTheRemoteOwner()
    {
        using var f = new CliFixture();
        var run = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/debug\n/v\n/q /debug upload secret-address\n/quit\n");
        Assert.True(run.Code == 0, run.Error);
        Assert.Contains(HermesDiagnostics.Summary(null), run.Out);
        Assert.DoesNotContain("Tool groups", run.Out);
        Assert.Contains("idle prompt", run.Error);
        Assert.DoesNotContain("secret-address", run.Out + run.Error);
        Assert.Empty(f.Requests);
    }
}
