using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Cli.Tests;

public sealed class LoopCommandTests
{
    [Fact]
    public async Task LoopCanBeSavedDeclinedAndResumedWithoutInheritingConsent()
    {
        using var f = new CliFixture();
        var prepared = await f.RunWith("/loop 5m Check deployment --times 1\nn\n/loop status\n/quit\n", true, "chat", "--yes");
        Assert.Contains("Every 5m", prepared.Out);
        Assert.Contains("Loop paused", prepared.Out);
        Assert.Empty(f.Requests);
        var status = (await f.Ok("sessions", "loop", "latest", "--json")).Json;
        var id = status.GetProperty("sessionId").GetString()!;
        Assert.Equal("Check deployment", status.GetProperty("loop").GetProperty("prompt").GetString());
        var result = await f.RunWith("/loop resume\ny\n/loop status\n/retry\n/quit\n", true, "chat", "-r", id);
        Assert.Contains("Check 1/1", result.Error);
        Assert.Contains("Exhausted", result.Out);
        Assert.Contains("automatic prompt", result.Error);
        Assert.Contains("Check deployment", Assert.Single(f.Requests).Messages.Last().Content);
        using var owner = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal(LoopStatus.Exhausted, owner.CurrentLoop(id)!.Status);
        await f.RunWith("/loop stop\ny\n/quit\n", true, "chat", "-r", id);
        Assert.Null(owner.CurrentLoop(id));
    }

    [Fact]
    public async Task SelfPacedLoopOperatesWithAnExplicitConditionAndDoesNotPrintJudgment()
    {
        using var f = new CliFixture();
        f.Answer = (request, _) => Task.FromResult(new ChatMessage("assistant",
            request.Messages[0].Content.StartsWith("Evaluate the user's standing goal", StringComparison.Ordinal)
                ? """{"verdict":"done","reason":"Job finished","evidence":["The release job finished at 12:45 UTC."]}"""
                : "The release job finished at 12:45 UTC.\nLOOP_COMPLETE"));
        var result = await f.RunWith("/loop Check job --until release is ready --times 2\ny\n/loop\n/quit\n", true, "chat");
        Assert.Contains("Self-paced", result.Out);
        Assert.Contains("Done", result.Out);
        Assert.Contains("Evaluating stop condition", result.Error);
        Assert.DoesNotContain("verdict", result.Out);
        Assert.Equal(2, f.Requests.Count);
        Assert.Empty(f.Requests.Last().Tools);
    }

    [Fact]
    public async Task LoopRejectsInvalidOrNoninteractiveInputsBeforeSaving()
    {
        using var f = new CliFixture();
        var malformed = await f.RunWith("/loop Check --times 0\n/loop --forever\n/quit\n", true, "chat");
        Assert.Contains("1", malformed.Error);
        var piped = await f.RunWith("/loop Check now\n/quit\n", false, "chat", "--interactive", "--yes");
        Assert.Contains("interactive terminal", piped.Error);
        using var owner = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(owner.Store.List());
        Assert.Empty(f.Requests);
    }
}
