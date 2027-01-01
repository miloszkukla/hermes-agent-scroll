using Hermes.Application;
using Hermes.Runtime;

namespace Hermes.Cli.Tests;

public sealed class TerminalFastTests
{
    private const string Price = "Accept possible extra charges";
    private const string Prompt = "/fast fast\ny\n";

    private static void Configure(CliFixture f, string model = "gpt-5.4") =>
        f.Profile.Save(f.Profile.Load() with
        {
            Protocol = ProviderKind.ChatCompletions, BaseUrl = "https://api.openai.com/v1", Model = model
        });

    private static FastMode?[] Choices(CliFixture f) => [.. f.Requests.Select(r => r.Options.FastWindow?.Mode)];

    [Theory]
    [InlineData("fast", FastMode.Fast)]
    [InlineData("on", FastMode.Fast)]
    [InlineData("auto", FastMode.Auto)]
    [InlineData("cold", FastMode.Cold)]
    [InlineData("ultrafast", FastMode.Ultrafast)]
    [InlineData("ultra", FastMode.Ultrafast)]
    public async Task ReviewBindsOnlyFreshDirectMessagesInThisChat(string word, FastMode mode)
    {
        using var f = new CliFixture();
        string model = mode == FastMode.Ultrafast ? "gpt-6-astra" : "gpt-5.4";
        Configure(f, model);
        var result = await f.RunWith($"/fast {word}\ny\none\n/fast status\ntwo\n/fast off\nthree\n/exit\n", true, "chat", "--yes");
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(1, result.Error.Split(Price).Length - 1);
        string beforeConfirmation = result.Error.Split(Price)[0];
        Assert.Contains("api.openai.com", beforeConfirmation);
        Assert.Contains(model, beforeConfirmation);
        Assert.Contains("[" + FastCommand.Word(mode) + "] you", result.Error);
        Assert.Contains("Selected speed", result.Out);
        Assert.Contains("normal", result.Out);
        Assert.Equal([mode, mode, null], Choices(f));
        Assert.NotSame(f.Requests[0].Options.FastWindow, f.Requests[1].Options.FastWindow);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = Assert.Single(host.Store.List());
        Assert.Equal(["one", "two", "three"], host.Store.Messages(chat.Id).Where(m => m.Role == "user").Select(m => m.Content));
        await f.RunWith("another window\n/quit\n", true, "chat", "-r", chat.Id);
        Assert.Null(f.Requests[^1].Options.FastWindow);
    }

    [Fact]
    public async Task DeclinesAndStatusDoNotChangeTheChoiceOrCreateAnEmptyChat()
    {
        using var f = new CliFixture();
        Configure(f);
        var result = await f.RunWith("/fast\n/fast on\nn\n/fast auto\ny\n/fast fast\nn\n/fast status\n/fast normal\n/exit\n",
            true, "chat", "--yes");
        Assert.Equal(3, result.Error.Split(Price).Length - 1);
        Assert.Equal(2, result.Error.Split("Speed change declined").Length - 1);
        Assert.Contains("[auto] you", result.Error);
        Assert.Contains("Speed • normal", result.Out);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Fact]
    public async Task GlobalMalformedOrUnsupportedChoicesNeverPromptOrReachInference()
    {
        using var f = new CliFixture();
        Configure(f);
        var malformed = await f.RunWith("/fast --global\n/fast fast --global\n/fast no\n/fast on extra\n/fast ultra\n/quit\n",
            true, "chat", "--yes");
        Assert.DoesNotContain(Price, malformed.Error);
        f.Profile.Save(f.Profile.Load() with { BaseUrl = "https://example.invalid/v1" });
        var other = await f.RunWith("/fast on\n/quit\n", true, "chat", "--yes");
        Assert.DoesNotContain(Price, other.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ChoicesAreRetiredByModelSelectionNewChatOrRetry()
    {
        using var f = new CliFixture();
        Configure(f);
        var run = await f.RunWith(Prompt + "first\n/model gpt-5.4\nplain\n" + Prompt + "/new\nnext\n" +
            Prompt + "priced\n/retry\nplain retry branch\n/quit\n",
            true, "chat");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal([FastMode.Fast, null, null, FastMode.Fast, null, null], Choices(f));
    }

    [Fact]
    public async Task AQueueCommandCannotAdoptAnUnboundChoice()
    {
        using var f = new CliFixture();
        Configure(f);
        var run = await f.RunWith(Prompt + "/q first from queue\nplain after queue\n/quit\n", true, "chat");
        Assert.Contains("Speed choice cleared", run.Error);
        Assert.Equal([null, null], Choices(f));
    }

    [Fact]
    public async Task AttachmentsQueuedTextAndRestoredReferencesKeepTheirExistingFlow()
    {
        using var f = new CliFixture();
        Configure(f);
        string note = Path.Combine(f.Workspace, "note.md");
        await File.WriteAllTextAsync(note, "attached fixture", f.Token);
        var run = await f.RunWith(Prompt + "one\n/q ordinary queue item\n" + $"/attach {note}\nwith a file\n" +
            "@file:note.md\nn\n/fast status\n/draft\ny\ndirect again\n/quit\n", true, "chat");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal([FastMode.Fast, null, null, null, FastMode.Fast], Choices(f));
        Assert.Equal("ordinary queue item", f.Requests[1].Messages.Last(m => m.Role == "user").Content);
        Assert.Equal("note.md", Assert.Single(f.Requests[2].Messages.Last(m => m.Role == "user").Attachments!).Name);
        Assert.Contains("attached fixture", f.Requests[3].Messages.Last(m => m.Role == "user").Content);
    }

    [Fact]
    public async Task NoScopeCanBeGrantedThroughReportsQueueDrainOrPrivateReplay()
    {
        using var f = new CliFixture();
        Configure(f);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        string id = host.CreateChat(workspace: f.Workspace).Id;
        host.Store.Append(id, new("user", "/fast on"));
        host.Store.EnqueueInput(id, "/fast cold", []);
        host.Store.SaveDraft(id, "preserve");
        var run = await f.RunWith("/retry\n/q drain\n/fast status\n/quit\n", true, "chat", "-r", id, "--yes");
        Assert.Equal(2, run.Error.Split("Type /fast at the idle prompt").Length - 1);
        Assert.DoesNotContain(Price, run.Error);
        Assert.Equal("preserve", host.Store.Get(id)?.Draft);
        Assert.Equal("/fast cold", Assert.Single(host.Store.QueuedInputs(id)).Text);
        Assert.Single(host.Store.List());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ProviderChangeDuringApprovalInvalidatesTheReviewWithoutASend()
    {
        using var f = new CliFixture();
        Configure(f);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var run = f.App(terminal.Input, output, terminal, true).RunAsync(["chat", "--home", f.Root], f.Token);
        terminal.Send("/fast auto");
        var details = await terminal.ExpectAsync(Price);
        Assert.Contains("gpt-5.4", details);
        f.Profile.Save(f.Profile.Load() with { Model = "other" });
        terminal.Send("y", "/fast status", "/quit");
        Assert.Equal(0, await run);
        Assert.DoesNotContain("[auto] you", terminal.ToString());
        Assert.Contains("Speed • normal", output.ToString());
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/fast")]
    [InlineData("/fast auto")]
    [InlineData("/FAST ultra")]
    [InlineData("/q add /fast off")]
    [InlineData("/queue edit 2 /fast cold")]
    [InlineData("/s /fast on")]
    public async Task UnattendedAndQueuedControlsAreNotModelInput(string command)
    {
        using var f = new CliFixture();
        Configure(f);
        Assert.True(TerminalEditor.IsPrivateCommand(command));
        Assert.NotEqual(0, (await f.Run("chat", "-z", command, "--yes")).Code);
        Assert.NotEqual(0, (await f.RunWith(command + "\n", false, "batch")).Code);
        var result = await f.RunWith(command + "\n/quit\n", false, "chat", "--interactive", "--yes");
        Assert.DoesNotContain(Price, result.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task GatewayRefusesEvenNestedSpeedControls()
    {
        using var f = new CliFixture();
        Configure(f);
        var run = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/fast\n/fast on\n/q /fast cold\n/steer /fast off\n/exit\n");
        Assert.Equal(0, run.Code);
        Assert.Equal(4, run.Error.Split("Type /fast at the idle prompt").Length - 1);
        Assert.DoesNotContain(Price, run.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public void ChoiceStaysVisibleWithoutTheOptionalStatusBarAndRecallRemainsMarkedAfterEditing()
    {
        Assert.Contains("[cold] you", TerminalEditor.Layout("", 0, 80, 10, speed: "cold").Lines[0]);
        var buffer = new PromptBuffer(["old"], []);
        buffer.Handle(new('\0', ConsoleKey.UpArrow, false, false, false));
        buffer.Handle(new('!', (ConsoleKey)0, false, false, false));
        Assert.True(buffer.Recalled);
        buffer.Handle(new('\u001b', ConsoleKey.Escape, false, false, false));
        Assert.False(buffer.Recalled);
        Assert.Contains(TerminalCatalog.BuiltIns(TerminalSurface.Private), c => c.Name == "/fast");
        Assert.DoesNotContain(TerminalCatalog.BuiltIns(TerminalSurface.Local), c => c.Name == "/fast");
        Assert.DoesNotContain(TerminalCatalog.BuiltIns(TerminalSurface.Connected), c => c.Name == "/fast");
    }
}
