using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed partial class TerminalBundleTests
{
    [Theory]
    [InlineData("/bundles")]
    [InlineData("/daily-run private instruction")]
    [InlineData("  /DAILY_RUN  text")]
    [InlineData("/q /daily-run asynchronous")]
    [InlineData("/s /daily_run steer")]
    [InlineData("/queue edit 1 /daily_run")]
    public async Task PrivateAliasesAreRefusedInPipesAndUnattendedCalls(string line)
    {
        using var f = new CliFixture();
        Seed(f);
        foreach (var run in new[]
        {
            await f.Run("chat", "-z", line, "--yes"),
            await f.RunWith(line + "\n", false, "chat", "--yes"),
            await f.RunWith(line + "\n", false, "batch"),
        })
        {
            Assert.NotEqual(0, run.Code);
            Assert.DoesNotContain("Allow once?", run.Error);
            Assert.DoesNotContain("Consult @file:", run.Out + run.Error);
        }
        var redirected = await f.RunWith(line + "\n/quit\n", false, "chat", "--interactive", "--yes");
        Assert.DoesNotContain("Allow once?", redirected.Error);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
        Assert.False(File.Exists(Ledger(f)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task TrajectoryGenerationRejectsBothPlainAndStructuredCommands()
    {
        using var f = new CliFixture();
        Seed(f);
        const string input = "/daily_run direct\n{\"prompt\":\"/daily-run structured\"}\n/bundles\n";
        var result = await f.RunWith(input, false, "batch", "generate", "--output", Path.Join(f.Root, "data"), "--json");
        Assert.NotEqual(0, result.Code);
        Assert.Equal(3, result.Json.GetProperty("failures").GetInt32());
        Assert.DoesNotContain("direct", result.Error);
        Assert.DoesNotContain("structured", result.Error);
        Assert.False(File.Exists(Ledger(f)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task GatewayRefusesLocalBundleDiscoveryAndInvocationIncludingSteering()
    {
        using var f = new CliFixture();
        Seed(f);
        var run = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"],
            _ => Task.CompletedTask, lines: "/bundles\n/daily_run text\n/q /daily-run text\n/s /daily-run steer\n/exit\n");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(4, run.Error.Split("Type skill bundle commands").Length - 1);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.DoesNotContain("first-guide", run.Error + run.Out);
        Assert.False(File.Exists(Ledger(f)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task StagedFilesAndSingleSkillsRemainForTheNextOrdinaryTurn()
    {
        using var f = new CliFixture();
        Seed(f);
        string file = Path.Combine(f.Workspace, "note.md");
        File.WriteAllText(file, "Pending attachment.");
        var run = await f.RunWith($"/attach {file}\n/skill second-guide\n/daily-run forbidden\nRegular prompt\n/quit\n",
            true, "chat", "--yes");
        Assert.Contains("pending files", run.Error);
        Assert.DoesNotContain("Allow once?", run.Error);
        var user = Assert.Single(f.Requests).Messages[^1];
        Assert.Contains("Review the other source.", user.Content);
        Assert.EndsWith("Regular prompt", user.Content);
        Assert.DoesNotContain("forbidden", user.Content);
        Assert.Equal("note.md", Assert.Single(user.Attachments!).Name);
    }

    [Fact]
    public async Task ExistingDraftAndHeldQueueAreNeverAppliedAsBundleInput()
    {
        using var f = new CliFixture();
        Seed(f);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        string original = "/daily-run saved text";
        host.Store.EnqueueInput(chat.Id, original, []);
        host.Store.SaveDraft(chat.Id, "Preserve draft");
        var run = await f.RunWith("/daily_run\n/q add /daily-run pending\n/q edit 1 /daily-run edit\n/q drain\n/quit\n",
            true, "chat", "-r", chat.Id, "--yes");
        Assert.Contains("pending queue", run.Error);
        Assert.Equal(3, run.Error.Split("Type skill bundle commands").Length - 1);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.Equal("Preserve draft", host.Store.Get(chat.Id)!.Draft);
        Assert.Equal(original, Assert.Single(host.Store.QueuedInputs(chat.Id)).Text);
        Assert.Empty(host.Store.Messages(chat.Id));
        Assert.False(File.Exists(Ledger(f)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ReusingTheCommandRunnerDoesNotCarryAliasesIntoADifferentProfile()
    {
        using var f = new CliFixture();
        Seed(f);
        var other = new Profile(f.Root, "second");
        other.Save(f.Profile.Load());
        var folder = Directory.CreateDirectory(Path.Combine(other.Home, "skills", "daily-run"));
        File.WriteAllText(Path.Combine(folder.FullName, "SKILL.md"),
            Hermes.Tools.SkillCatalog.Template("daily-run", "Second guide.", "Only the second profile."));
        using var input = new StringReader("/daily-run private\n/quit\n");
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var runner = f.App(input, output, diagnostics, true);
        Assert.Equal(0, await runner.RunAsync(["--home", f.Root, "bundles", "list"], f.Token));
        Assert.Contains("/daily-run", output.ToString());
        Assert.Equal(0, await runner.RunAsync(["--home", f.Root, "--profile", "second", "chat"], f.Token));
        var message = Assert.Single(f.Requests).Messages[^1];
        Assert.Contains("Only the second profile.", message.Content);
        Assert.DoesNotContain("Consult @file:", message.Content);
        Assert.DoesNotContain("skill_bundle", diagnostics.ToString());
        Assert.False(File.Exists(Ledger(f)));
    }

    [Fact]
    public async Task APrivateHeldMessageIsPreservedOnRefusal()
    {
        using var f = new CliFixture();
        Seed(f);
        var run = await f.RunWith("/pause\nKeep this prompt\n/pause off\n/daily-run forbidden\n/draft\n/quit\n",
            true, "chat", "--yes");
        Assert.Contains("pending /draft", run.Error);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.Equal("Keep this prompt", Assert.Single(f.Requests).Messages[^1].Content);
        Assert.False(File.Exists(Ledger(f)));
    }

    [Fact]
    public async Task BundleAfterAStackedSkillIsNotMisreadAsAnIndividualGuide()
    {
        using var f = new CliFixture();
        Seed(f);
        var run = await f.RunWith("/first-guide /daily-run task\n/quit\n", true, "chat");
        Assert.Contains("Use a bundle on its own", run.Error);
        Assert.False(File.Exists(Ledger(f)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task OrdinaryProseAndAnExplicitlyApprovedComposerExampleStayLiteral()
    {
        using var f = new CliFixture();
        Seed(f);
        using var input = new StringReader("/compose\ny\nExample of /daily-run\n/quit\n");
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        const string example = "/daily-run literal";
        var editor = new PromptComposer
        {
            Variable = _ => "fixture",
            Run = (start, _) =>
            {
                File.WriteAllText(Assert.Single(start.ArgumentList), example);
                return Task.FromResult(0);
            }
        };
        var app = new CliApplication(input, output, diagnostics, true, f.CreateProvider) { Composer = editor };
        Assert.Equal(0, await app.RunAsync(["--home", f.Root, "chat", "--yes"], f.Token));
        Assert.Contains("Send one message", diagnostics.ToString());
        Assert.DoesNotContain("Send this skill bundle?", diagnostics.ToString());
        Assert.Equal([example, "Example of /daily-run"], f.Requests.Select(r => r.Messages[^1].Content));
        Assert.False(File.Exists(Ledger(f)));
    }

    [Fact]
    public async Task SharedChatCannotLoadABundle()
    {
        using var f = new CliFixture();
        Seed(f);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.Store.Create("Shared", f.Workspace, apiManaged: true);
        var run = await f.RunWith("/daily-run\n/quit\n", true, "chat", "-r", chat.Id);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.Empty(host.Store.Messages(chat.Id));
        Assert.False(File.Exists(Ledger(f)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task CancellingABundleApprovalDoesNotCreateAChat()
    {
        using var f = new CliFixture();
        Seed(f);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        var run = f.App(terminal.Input, output, terminal, true).RunAsync(["--home", f.Root, "chat", "--yes"], cts.Token);
        terminal.Send("/daily-run");
        await terminal.ExpectAsync("Allow once?");
        cts.Cancel();
        Assert.Equal(130, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
        Assert.False(File.Exists(Ledger(f)));
        Assert.Empty(f.Requests);
    }
}
