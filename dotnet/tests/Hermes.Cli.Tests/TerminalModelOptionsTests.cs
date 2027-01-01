using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class TerminalModelOptionsTests
{
    private const string Review = "accept possible changes to charges";

    [Fact]
    public async Task APrivateCombinedChoiceIsReviewedAndConfinedToOneSession()
    {
        using var f = new CliFixture();
        var original = File.ReadAllText(f.Profile.SettingsPath);
        var run = await f.RunWith("/model Org/model:v2 --session --reasoning HIGH\ny\none\n/reasoning\n" +
            "two\n/new\nordinary\n/quit\n", true, "chat", "--yes");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(1, run.Error.Split(Review).Length - 1);
        Assert.Contains("reasoning_effort = high", run.Error);
        Assert.Contains("Org/model:v2", run.Error);
        Assert.Contains("[reasoning high] you", run.Error);
        Assert.Contains("Direct reasoning • high", run.Out);
        Assert.DoesNotContain(f.ApiKey, run.Out + run.Error);
        Assert.DoesNotContain("profile-private", run.Out + run.Error);
        Assert.Equal(["Org/model:v2", "Org/model:v2", "stored-model"], f.Requests.Select(r => r.Options.Model));
        Assert.Equal(["high", "high", null], f.Requests.Select(r => r.Options.ReasoningEffort));
        Assert.Equal(["one", "two", "ordinary"], f.Requests.Select(r => r.Messages[^1].Content));
        Assert.Equal(original, File.ReadAllText(f.Profile.SettingsPath));
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal(2, host.Store.List().Count);
        var stored = Assert.Single(host.Store.List(), s => s.Model == "Org/model:v2");
        Assert.DoesNotContain(host.Store.Messages(stored.Id), r => r.Content.Contains("--reasoning"));
        var resumed = await f.RunWith("back\n/quit\n", true, "chat", "--resume", stored.Id);
        Assert.True(resumed.Code == 0, resumed.Error);
        Assert.Equal("Org/model:v2", f.Requests.Last().Options.Model);
        Assert.Null(f.Requests.Last().Options.ReasoningEffort);
    }

    [Fact]
    public async Task ResetRestoresStoredModelAndClearsTheEffortWithoutChangingHistory()
    {
        using var f = new CliFixture();
        var run = await f.RunWith("/model alternate --session\none\n/reasoning medium --session\ny\ntwo\n" +
            "/model reset\ny\nthree\n/model\n/quit\n", true, "chat", "--model", "invocation");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(["alternate", "alternate", "stored-model"], f.Requests.Select(r => r.Options.Model));
        Assert.Equal([null, "medium", null], f.Requests.Select(r => r.Options.ReasoningEffort));
        Assert.Equal(["one", "two", "three"], f.Requests.Last().Messages.Where(m => m.Role == "user").Select(m => m.Content));
        Assert.Equal(2, run.Error.Split(Review).Length - 1);
        Assert.Equal("stored-model", f.Profile.Load().Model);
    }

    [Fact]
    public async Task NoneMeansExplicitDisableWhileResetReturnsToTheConfiguredLevel()
    {
        using var f = new CliFixture();
        var run = await f.RunWith("/reasoning --session off\ny\none\n/reasoning reset\ntwo\n/quit\n", true,
            "chat", "--reasoning", "low");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(["none", "low"], f.Requests.Select(r => r.Options.ReasoningEffort));
        Assert.Contains("configured low", run.Out);
        Assert.Null(f.Profile.Load().Effort);
    }

    [Fact]
    public async Task ExplicitDeclinesDoNotConsumeTheOldSettingsEvenWithYes()
    {
        using var f = new CliFixture();
        var run = await f.RunWith("/reasoning high\ny\n/reasoning medium\nn\n/model other --reasoning none\nn\n" +
            "/reasoning status\nstill here\n/quit\n", true, "chat", "--yes");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(3, run.Error.Split(Review).Length - 1);
        Assert.Equal(2, run.Error.Split("Model and reasoning unchanged").Length - 1);
        var actual = Assert.Single(f.Requests);
        Assert.Equal("high", actual.Options.ReasoningEffort);
        Assert.Equal("stored-model", actual.Options.Model);
        Assert.Equal("still here", actual.Messages[^1].Content);
    }

    [Fact]
    public async Task ALocalRateIncreaseRequiresReviewAndNeverChangesTheProfile()
    {
        using var f = new CliFixture();
        File.WriteAllText(UsagePricing.FilePath(f.Profile), """{"models":{"stored-model":{"input":0.1},"priced":{"input":42}}}""");
        var run = await f.RunWith("/model priced\nn\nordinary\n/model priced --session\ny\ncostly\n/quit\n",
            true, "chat", "--yes");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(2, run.Error.Split(Review).Length - 1);
        Assert.Contains("input 42", run.Error);
        Assert.Equal(["stored-model", "priced"], f.Requests.Select(r => r.Options.Model));
        Assert.Equal("stored-model", f.Profile.Load().Model);
    }

    [Theory]
    [InlineData("/model unknown --global")]
    [InlineData("/model preview --once")]
    [InlineData("/model other --provider private-value")]
    [InlineData("/model reset --session")]
    [InlineData("/model other --reasoning persistent")]
    [InlineData("/reasoning high --global")]
    [InlineData("/reasoning private-value")]
    [InlineData("/reasoning show")]
    [InlineData("/reasoning full")]
    [InlineData("/q /model alternate")]
    [InlineData("/q /reasoning high")]
    [InlineData("/s /reasoning high")]
    public async Task UnknownOrNestedOptionsNeverReachAnyModel(string input)
    {
        using var f = new CliFixture();
        var result = await f.RunWith(input + "\nonly prompt\n/quit\n", true, "chat", "--yes");
        Assert.True(result.Code == 0, result.Error);
        Assert.DoesNotContain(Review, result.Error);
        Assert.DoesNotContain("private-value", result.Out + result.Error);
        var row = Assert.Single(f.Requests);
        Assert.Equal("stored-model", row.Options.Model);
        Assert.Null(row.Options.ReasoningEffort);
        Assert.Equal("only prompt", row.Messages[^1].Content);
    }

    [Fact]
    public async Task UnattendedRedirectedAndConnectedCommandsNeverBecomeProviderMessages()
    {
        using var f = new CliFixture();
        var batch = await f.RunWith("", false, "-z", "/model other");
        Assert.NotEqual(0, batch.Code);
        var redirected = await f.RunWith("/reasoning low\n/model other\n/quit\n", false, "--interactive");
        Assert.Contains("private local chat", redirected.Error);
        var connected = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/model alternate\n/reasoning high\n/quit\n");
        Assert.Contains("private local chat", connected.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task HeldQueueRetainsItsPayloadAndBlocksRouteChangesAndEffort()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateInteractiveChat(workspace: f.Workspace);
        string item = host.Store.EnqueueInput(chat.Id, "pending", []).Id;
        var run = await f.RunWith("/model alternate\n/reasoning medium\n/q list\n/quit\n", true, "chat", "-r", chat.Id);
        Assert.Contains("Resolve the held queue", run.Error);
        Assert.Equal(item, Assert.Single(host.Store.QueuedInputs(chat.Id)).Id);
        Assert.Equal(chat.Model, host.Store.Get(chat.Id)!.Model);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task SpeedAndReasoningHaveSeparateChargesAndCannotSilentlyCombine()
    {
        using var f = new CliFixture();
        f.Profile.Save(f.Profile.Load() with { Model = "gpt-5.4", BaseUrl = "https://api.openai.com/v1" });
        var result = await f.RunWith("/fast on\ny\n/reasoning medium\none\n/fast off\n/reasoning medium\ny\n" +
            "/fast on\ntwo\n/reasoning reset\nthree\n/exit\n", true, "chat");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("Use /fast off", result.Error);
        Assert.Contains("Use /reasoning reset", result.Error);
        Assert.Equal([null, "medium", null], f.Requests.Select(r => r.Options.ReasoningEffort));
        Assert.Equal([true, false, false], f.Requests.Select(r => r.Options.FastWindow != null));
    }
}
