using System.Text.Json;
using Hermes.Messaging;

namespace Hermes.Cli.Tests;

public sealed class TerminalPlatformTests
{
    private static PlatformRun Start(CliFixture fixture)
    {
        var run = PlatformRun.Start(Path.Combine(fixture.Profile.Home, "messaging.db"), ["telegram", "matrix"], fixture.Token);
        run.Connected("matrix");
        run.Retry("telegram");
        return run;
    }

    [Fact]
    public async Task PrivateTerminalReviewsEveryChangeAndListsOnlySafeFields()
    {
        using var f = new CliFixture();
        using var owner = Start(f);
        var list = await f.Ok("platforms", "list", "--json");
        using var document = JsonDocument.Parse(list.Out);
        Assert.True(document.RootElement.GetProperty("running").GetBoolean());
        var rows = document.RootElement.GetProperty("platforms");
        Assert.Equal(2, rows.GetArrayLength());
        Assert.Equal("retrying", rows[0].GetProperty("state").GetString());
        Assert.True(rows[0].GetProperty("canPause").GetBoolean());
        Assert.Equal("connected", rows[1].GetProperty("state").GetString());
        Assert.DoesNotContain("revision", list.Out);
        Assert.DoesNotContain("owner", list.Out);
        Assert.DoesNotContain(f.Root, list.Out);

        var run = await f.RunWith("/platforms list\n/platforms pause Telegram\nn\n/platforms pause TELEGRAM\ny\n/exit\n",
            true, "chat", "--yes");
        Assert.Equal(0, run.Code);
        Assert.Equal(2, run.Error.Split("Allow once?").Length - 1);
        Assert.Contains("Declined.", run.Error);
        Assert.Contains("telegram · reconnection paused", run.Error);
        Assert.Contains("matrix · connected", run.Error);

        var declined = await f.RunWith("n\n", true, "platforms", "resume", "telegram", "--yes");
        Assert.Contains("Declined.", declined.Error);
        Assert.Contains("reconnection paused", (await f.Ok("platforms")).Out);
        var resumed = await f.RunWith("y\n", true, "platforms", "resume", "telegram");
        Assert.Equal(0, resumed.Code);
        Assert.Contains("Allow once?", resumed.Error);
        Assert.Contains("telegram · retry requested", resumed.Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RetiredNamesOnlyPointToTheCurrentCommand()
    {
        using var f = new CliFixture();
        using var owner = Start(f);
        var run = await f.RunWith("/gateway list\n/platform pause Telegram\n/exit\n", true, "chat", "--yes");
        Assert.Equal(0, run.Code);
        Assert.Equal(2, run.Error.Split("Use /platforms instead.").Length - 1);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.DoesNotContain("Messaging host running.", run.Error);
        Assert.Contains("telegram · retrying", (await f.Ok("platforms")).Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RejectsInvalidAndRedirectedActionsWithoutEchoingTheArgument()
    {
        using var f = new CliFixture();
        using var owner = Start(f);
        foreach (var run in new[]
        {
            await f.RunWith("y\n", false, "platforms", "pause", "telegram", "--yes"),
            await f.RunWith("y\n", true, "platforms", "pause", "telegram", "--json"),
            await f.RunWith("y\n", true, "platforms", "pause", "matrix"),
            await f.RunWith("y\n", true, "platforms", "pause", "secret-token"),
            await f.RunWith("y\n", true, "platforms", "pause", "telegram", "secret-token"),
            await f.RunWith("y\n", true, "platforms", "list", "--gateway")
        })
        {
            Assert.NotEqual(0, run.Code);
            Assert.DoesNotContain("Allow once?", run.Error);
            Assert.DoesNotContain("secret-token", run.Out + run.Error);
        }
        Assert.Contains("telegram · retrying", (await f.Ok("platforms")).Out);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/platforms pause telegram")]
    [InlineData("/platform list")]
    [InlineData("/gateway resume telegram")]
    [InlineData("/q /platforms pause telegram")]
    [InlineData("/queue edit 1 /platform list")]
    [InlineData("/steer /gateway resume telegram")]
    public async Task NeverForwardsToAProviderOrThroughTheQueue(string line)
    {
        using var f = new CliFixture();
        using var owner = Start(f);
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
            Assert.DoesNotContain("Messaging host running.", run.Out + run.Error);
        }
        Assert.Contains("telegram · retrying", (await f.Ok("platforms")).Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ConnectedChatCannotViewOrAlterAPrivateHost()
    {
        using var f = new CliFixture();
        using var owner = Start(f);
        var run = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/platforms\n/platform pause telegram\n/q /gateway list\n/s /platforms resume telegram\n/exit\n");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(4, run.Error.Split("idle private terminal").Length - 1);
        Assert.DoesNotContain("Messaging host running.", run.Error);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.Contains("telegram · retrying", (await f.Ok("platforms")).Out);
        Assert.Empty(f.Requests);
    }
}
