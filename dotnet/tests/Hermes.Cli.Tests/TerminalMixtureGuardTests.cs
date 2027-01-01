using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed partial class TerminalMixtureTests
{
    [Theory]
    [InlineData("/moa")]
    [InlineData("  /MOA hidden question")]
    [InlineData("/moa --draft")]
    [InlineData("/q /moa next")]
    [InlineData("/queue edit 1 /moa next")]
    [InlineData("/steer /moa question")]
    public async Task PrivateMixtureControlsAreNeverPipedOrQueuedIntoOrdinaryChat(string line)
    {
        using var f = new CliFixture();
        Configure(f);
        Assert.True(TerminalEditor.IsPrivateCommand(line));
        foreach (var run in new[]
        {
            await f.Run("chat", "-z", line, "--yes"),
            await f.RunWith(line + "\n", false, "chat", "--yes"),
            await f.RunWith(line + "\n", false, "batch"),
        })
        {
            Assert.NotEqual(0, run.Code);
            Assert.DoesNotContain("Allow once?", run.Error);
            Assert.DoesNotContain("first.invalid", run.Out + run.Error);
        }
        var redirected = await f.RunWith(line + "\n/quit\n", false, "chat", "--interactive", "--yes");
        Assert.DoesNotContain("Allow once?", redirected.Error);
        Assert.DoesNotContain("first.invalid", redirected.Error + redirected.Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task GatewayHasNoAccessToLocalMixtureRoutesOrActions()
    {
        using var f = new CliFixture();
        Configure(f);
        var run = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/moa status\n/moa question\n/q /moa other\n/s /moa --draft\n/exit\n");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(4, run.Error.Split("Type /moa at the idle prompt").Length - 1);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.DoesNotContain("first.invalid", run.Out + run.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task NeitherRemoteOwnedChatsNorClaimsOnHeldWorkCanUseAMixture()
    {
        using var f = new CliFixture();
        Configure(f);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var shared = host.Store.Create("Shared", f.Workspace, apiManaged: true);
        var other = await f.RunWith("/moa question\n/quit\n", true, "chat", "-r", shared.Id);
        Assert.DoesNotContain("Allow once?", other.Error);
        Assert.Empty(host.Store.Messages(shared.Id));
        var chat = host.CreateChat(workspace: f.Workspace);
        string original = "/moa held";
        host.Store.EnqueueInput(chat.Id, original, []);
        host.Store.SaveDraft(chat.Id, "Preserve draft");
        var run = await f.RunWith("/q add /moa next\n/q edit 1 /moa other\n/q drain\n/s /moa text\n/moa normal\n/quit\n",
            true, "chat", "-r", chat.Id, "--yes");
        Assert.Equal(4, run.Error.Split("Type /moa at the idle prompt").Length - 1);
        Assert.Contains("pending queue", run.Error);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.Equal(original, Assert.Single(host.Store.QueuedInputs(chat.Id)).Text);
        Assert.Equal("Preserve draft", host.Store.Get(chat.Id)!.Draft);
        Assert.Empty(host.Store.Messages(chat.Id));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task AttachmentsAndOrdinaryDraftRemainOnTheirOriginalPath()
    {
        using var f = new CliFixture();
        Configure(f);
        string file = Path.Combine(f.Workspace, "note.md");
        File.WriteAllText(file, "Pending attachment.");
        var result = await f.RunWith($"/attach {file}\n/moa not for the file\nRegular question\n" +
            "/pause\nUnsent ordinary question\n/pause off\n/moa not for the draft\n/draft\n/quit\n", true, "chat", "--yes");
        Assert.Contains("pending files", result.Error);
        Assert.Contains("pending /draft", result.Error);
        Assert.DoesNotContain("Allow once?", result.Error);
        Assert.Equal(2, f.Requests.Count);
        Assert.Equal("note.md", Assert.Single(f.Requests[0].Messages[^1].Attachments!).Name);
        Assert.Equal("Unsent ordinary question", f.Requests[1].Messages[^1].Content);
    }

    [Theory]
    [InlineData("/moa setup")]
    [InlineData("/moa clear")]
    [InlineData("/moa --draft")]
    [InlineData("/moa --")]
    [InlineData("/moa /new")]
    [InlineData("/moa --invalid")]
    [InlineData("/moa inspect @file:relative.txt")]
    [InlineData("/moa inspect @folder:documents")]
    [InlineData("/moa sk-example-pretend-credential")]
    public async Task InvalidInputAndSettingsActionsAreNotRequests(string line)
    {
        using var f = new CliFixture();
        Configure(f);
        var result = await f.RunWith(line + "\n/quit\n", true, "chat", "--yes");
        Assert.DoesNotContain("Allow once?", result.Error);
        Assert.DoesNotContain("Mixture draft held", result.Error);
        Assert.DoesNotContain("sk-example", result.Error + result.Out);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
        Assert.Equal(Routes, host.Mixtures.Read());
    }

    [Fact]
    public async Task MissingCredentialRetainsTheQuestionButSensitiveTextIsNeverStaged()
    {
        using var f = new CliFixture();
        string variable = "HERMES_CLI_TEST_" + Guid.NewGuid().ToString("N");
        Configure(f, Routes with { First = Routes.First with { KeyVariable = variable } });
        var result = await f.RunWith("/moa Keep this question\nOrdinary prompt\n/moa --discard\n/quit\n", true, "chat");
        Assert.Contains("Mixture draft held", result.Error);
        Assert.Contains("Discarded the mixture draft", result.Error);
        Assert.DoesNotContain("Allow once?", result.Error);
        const string key = "fake-validation-phrase-for-tests";
        try
        {
            Environment.SetEnvironmentVariable(variable, key);
            result = await f.RunWith($"/moa Display {key}\n/quit\n", true, "chat");
            Assert.DoesNotContain(key, result.Error + result.Out);
            Assert.DoesNotContain("Mixture draft held", result.Error);
            Assert.DoesNotContain("Allow once?", result.Error);
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Fact]
    public async Task ChangedSourceInvalidatesBothTheLiveReviewAndItsHeldDraft()
    {
        using var f = new CliFixture();
        Configure(f);
        var probe = new Probe(f);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var run = probe.App(terminal.Input, output, terminal).RunAsync(["--home", f.Root, "chat", "--yes"], f.Token);
        terminal.Send("/moa private");
        Assert.Contains("moa_advisors", await terminal.ExpectAsync("Allow once?"));
        string path = Path.Combine(f.Profile.Home, "moa.json");
        Profile.WriteAtomic(path, File.ReadAllText(path));
        terminal.Send("y", "/moa --draft", "/moa --discard", "/quit");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.Single(terminal.ToString().Split('\n'), line => line.Contains("Allow once?"));
        Assert.Contains("Mixture draft held", terminal.ToString());
        Assert.Empty(probe.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CtrlCDuringEitherReviewReturnsToTheQuestionWithoutOrdinaryReplay(bool second)
    {
        using var f = new CliFixture();
        Configure(f);
        var probe = new Probe(f);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var app = probe.App(terminal.Input, output, terminal);
        var run = app.RunAsync(["--home", f.Root, "chat", "--yes"], f.Token);
        terminal.Send("/moa interrupt this");
        await terminal.ExpectAsync("Allow once?");
        if (second)
        {
            terminal.Send("y");
            Assert.Contains("moa_aggregator", await terminal.ExpectAsync("Allow once?"));
        }
        Assert.True(app.Interrupt());
        await terminal.ExpectAsync("Mixture draft held");
        terminal.Send("/moa --discard", "/quit");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.Equal(second ? 2 : 0, probe.Requests.Count);
        Assert.DoesNotContain(probe.Requests, r => r.Options.Model is "synthesis" or "stored-model");
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        if (second) Assert.Empty(host.Store.Messages(Assert.Single(host.Store.List()).Id));
        else Assert.Empty(host.Store.List());
    }

    [Theory]
    [InlineData("/rewind 1")]
    [InlineData("/rewind fork 1")]
    [InlineData("/undo")]
    public async Task RewindStagesALiteralQuestionAndRequiresFreshBothReviews(string command)
    {
        using var f = new CliFixture();
        Configure(f);
        var probe = new Probe(f);
        var result = await probe.Run("/moa -- /status\ny\ny\n/retry\n" + command +
            "\nRemove the prefix\n/moa -- /new\nNormal question\n/moa --draft\ny\ny\n/quit\n");
        Assert.Equal(4, result.Error.Split("Allow once?").Length - 1);
        Assert.Contains("This question used a mixture", result.Error);
        Assert.Contains("/moa -- /status", result.Error);
        Assert.Contains("Keep the /moa -- prefix", result.Error);
        Assert.Contains("Mixture draft held", result.Error);
        var calls = probe.Requests.ToArray();
        Assert.Equal(6, calls.Length);
        Assert.Equal("/status", calls[0].Messages[0].Content);
        Assert.Equal("/new", calls[3].Messages[0].Content);
        Assert.DoesNotContain(calls, c => c.Options.Model == "stored-model");
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal(2, host.Store.List().Count);
        Assert.All(host.Store.List(), item => Assert.Equal(2, host.Store.Messages(item.Id).Count));
    }
}
