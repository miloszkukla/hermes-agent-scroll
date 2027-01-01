using System.Text.Json;
using Hermes.Application;
using Hermes.LocalModels;
using Hermes.LocalModels.Fixture;
using Hermes.LocalModels.Tests;

namespace Hermes.Cli.Tests;

public sealed class LocalModelChatTests
{
    private sealed record Selection(string Model, string Server)
    {
        public string[] Arguments => ["local", "chat", Model, "--executable", Server, "--context-window", "4096", "--output-tokens", "512"];
        public FakeServer.Launch Launch => JsonSerializer.Deserialize<FakeServer.Launch>(File.ReadAllText(Model + ".launch"))!;

        public void AssertStopped()
        {
            var launch = Launch;
            Assert.False(Directory.Exists("/proc/" + launch.Pid));
            Assert.False(Directory.Exists(launch.Directory));
        }
    }

    private static async Task<Selection> SelectAsync(CliFixture f, string? scenario = null)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && LocalServerSupport.IsSupported,
            "The isolated llama-server fixture requires supported Linux loopback process checks.");
        var model = Path.Combine(f.Workspace, "small model.gguf");
        File.WriteAllBytes(model, GgufFixture.Model());
        if (scenario != null) File.WriteAllText(model + ".scenario", scenario);
        var info = await LocalModelInspector.InspectAsync(model, 4096, f.Token);
        Assert.SkipWhen(info.Fit.State == LocalFitState.TooLarge,
            "The system memory budget is smaller than the CPU model runtime reserve.");
        return new(model, FakeServer.Prepare(f.Root));
    }

    [Fact]
    public async Task DecliningShowsTheSelectedEngineAndFileWithoutLaunchingOrCreatingHistory()
    {
        using var f = new CliFixture();
        var input = await SelectAsync(f);
        var result = await f.RunWith("n\n", true, input.Arguments);
        Assert.Equal(0, result.Code);
        Assert.Contains(input.Model, result.Error);
        Assert.Contains(input.Server, result.Error);
        Assert.Contains("SHA-256", result.Error);
        Assert.Contains("Allow once?", result.Error);
        Assert.Contains("declined", result.Error);
        Assert.DoesNotContain("Starting llama-server", result.Error);
        Assert.False(File.Exists(input.Model + ".pid"));
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Fact]
    public async Task PausedModelDoesNotLaunchAndAnActiveServerCanRetryOneHeldMessage()
    {
        using var f = new CliFixture();
        var input = await SelectAsync(f);
        await f.Ok("pause");
        var blocked = await f.RunWith("yes\n", true, input.Arguments);
        Assert.Equal(1, blocked.Code);
        Assert.DoesNotContain("Allow once?", blocked.Error);
        Assert.False(File.Exists(input.Model + ".pid"));
        await f.Ok("resume");
        var lines = "yes\n/pause break\nJust once\n/status\n/pause off\n/draft\n/draft\n/quit\n";
        var result = await f.RunWith(lines, true, input.Arguments);
        Assert.Equal(0, result.Code);
        Assert.Contains("Hermes is paused (break)", result.Out);
        Assert.Contains("Hermes resumed", result.Out);
        Assert.Contains("There is no held message", result.Error);
        Assert.Equal(["denied", "models", "probe", "chat"], File.ReadAllLines(input.Model + ".trace"));
        input.AssertStopped();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var session = Assert.Single(host.Store.List());
        Assert.Equal("Just once", Assert.Single(host.Store.Messages(session.Id), row => row.Role == "user").Content);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task QueueShortcutStaysPinnedAndCannotReplaceAHeldLocalDraft()
    {
        using var f = new CliFixture();
        var input = await SelectAsync(f);
        const string lines = "yes\n/plan do not send\n/init\n/bg task\n/review\n/q\n/q add /quit\n/s never\n/stop\n/pause break\n/q saved\n" +
            "/queue another\n/q list\n/pause off\n/draft\n/exit\n";
        var result = await f.RunWith(lines, true, input.Arguments);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("one serving slot", result.Error);
        Assert.Equal(2, result.Error.Split("GGUF chat has no project tools").Length - 1);
        Assert.Equal(2, result.Error.Split("Background jobs and reviews are unavailable").Length - 1);
        Assert.Contains("No active turn", result.Error);
        Assert.Contains("One held local message", result.Error);
        Assert.Contains("Use /draft first", result.Error);
        Assert.Equal(["denied", "models", "probe", "chat", "chat"], File.ReadAllLines(input.Model + ".trace"));
        input.AssertStopped();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        string id = Assert.Single(host.Store.List()).Id;
        Assert.Equal(["/quit", "saved"], host.Store.Messages(id).Where(row => row.Role == "user").Select(row => row.Content));
        Assert.Empty(host.Store.QueuedInputs(id));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task OneReviewedProcessReceivesOnlyTypedMessagesAndLeavesAnIsolatedTranscript()
    {
        using var f = new CliFixture();
        var input = await SelectAsync(f);
        var before = JsonSerializer.Serialize(f.Profile.Load());
        const string question = "What does @file:private.md mean?";
        File.WriteAllText(Path.Combine(f.Workspace, "private.md"), "private file contents");
        string lines = "yes\n/status\n/model other\n/resume latest\n/goal start\n/attach private.md\n" +
            "/learn\n" + question + "\nReply again\n/quit\n";
        var result = await f.RunWith(lines, true, input.Arguments);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(1, result.Error.Split("Allow once?").Length - 1);
        Assert.Equal(5, result.Error.Split("Command unavailable").Length - 1);
        Assert.DoesNotContain("workspace_references", result.Error);
        Assert.Contains("context   4096", result.Out);
        Assert.Contains("output limit   512", result.Out);
        Assert.Equal(2, result.Out.Split("Fixture ready").Length - 1);
        Assert.DoesNotContain(f.ApiKey, result.Error + result.Out);
        Assert.DoesNotContain("private file contents", result.Error + result.Out);
        Assert.Equal(before, JsonSerializer.Serialize(f.Profile.Load()));
        Assert.Empty(f.Requests);

        var launch = input.Launch;
        Assert.True(launch.PrivateKey && launch.PrivateDirectory && launch.CleanEnvironment);
        Assert.True(launch.LiteralArguments);
        Assert.Equal(4096, launch.ContextLength);
        Assert.Equal(["denied", "models", "probe", "chat", "chat"], File.ReadAllLines(input.Model + ".trace"));
        input.AssertStopped();

        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var session = Assert.Single(host.Store.List());
        Assert.False(session.ApiManaged);
        Assert.Null(session.Workspace);
        Assert.Equal(launch.Alias, session.Model);
        Assert.True(host.ReviewProvider(session.Id).NeedsConfirmation);
        var rows = host.Store.Messages(session.Id);
        Assert.Equal([question, "Reply again"], rows.Where(row => row.Role == "user").Select(row => row.Content));
        Assert.DoesNotContain(rows, row => row.Content.Contains("profile-private") || row.Content.Contains("private file contents"));
        Assert.Equal(2, host.Store.Usage().Requests);
    }

    [Fact]
    public async Task FailedStartupLeavesNoSessionAndNeverInvokesTheProfileRoute()
    {
        using var f = new CliFixture();
        var input = await SelectAsync(f, "reject");
        var result = await f.RunWith("y\nfirst question\n", true, input.Arguments);
        Assert.NotEqual(0, result.Code);
        Assert.DoesNotContain("you ›", result.Error);
        Assert.DoesNotContain("Fixture ready", result.Out);
        Assert.Empty(f.Requests);
        input.AssertStopped();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Fact]
    public async Task InterruptionDuringStartupDisposesTheUnreadyProcess()
    {
        using var f = new CliFixture();
        var input = await SelectAsync(f, "hang");
        using var reader = new StringReader("y\n");
        using var output = new StringWriter();
        using var log = new StringWriter();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(45));
        var pending = f.App(reader, output, log, true).RunAsync(["--home", f.Root, .. input.Arguments], lifetime.Token);
        while (!pending.IsCompleted && !File.Exists(input.Model + ".pid"))
            await Task.Delay(50, f.Token);
        await lifetime.CancelAsync();
        int code = await pending.WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        Assert.True(code == 130, log.ToString());
        Assert.Empty(output.ToString());
        Assert.DoesNotContain("you ›", log.ToString());
        input.AssertStopped();
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task LosingTheServerCancelsAnIdleTerminalReadWithoutStartingAnotherProvider()
    {
        using var f = new CliFixture();
        var input = await SelectAsync(f, "exit-on-signal");
        using var reader = new IdleTerminal(input.Model);
        using var output = new StringWriter();
        using var log = new StringWriter();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(45));
        int code = await f.App(reader, output, log, true).RunAsync(["--home", f.Root, .. input.Arguments], lifetime.Token);
        Assert.True(code == 1, log.ToString());
        Assert.Empty(output.ToString());
        Assert.Contains("selected local server stopped", log.ToString());
        Assert.True(reader.Interrupted);
        Assert.Empty(f.Requests);
        input.AssertStopped();
    }

    private sealed class IdleTerminal(string model) : TextReader
    {
        private bool _approved;
        internal bool Interrupted { get; private set; }

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            if (!_approved)
            {
                _approved = true;
                return "y";
            }
            File.WriteAllText(model + ".stop", "");
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            finally { Interrupted = cancellationToken.IsCancellationRequested; }
            return null;
        }
    }
}
