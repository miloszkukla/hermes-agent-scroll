using Hermes.Application;
using Hermes.Gateway.Tests;

namespace Hermes.Cli.Tests;

public sealed class TerminalComposeTests
{
    private static PromptComposer Editor(Func<string, string> result, int status = 0) => new()
    {
        Variable = _ => "fixture",
        Run = (start, _) =>
        {
            string file = Assert.Single(start.ArgumentList);
            string body = result(File.ReadAllText(file));
            File.WriteAllText(file, body);
            return Task.FromResult(status);
        }
    };

    private static async Task<CliResult> Run(CliFixture f, PromptComposer editor, string input, params string[] args)
    {
        using var source = new StringReader(input);
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var app = new CliApplication(source, output, diagnostics, true, f.CreateProvider) { Composer = editor };
        int code = await app.RunAsync(["--home", f.Root, "chat", .. args], f.Token);
        return new(code, output.ToString(), diagnostics.ToString());
    }

    [Theory]
    [InlineData("/prompt", "/quit")]
    [InlineData("/compose", "/q clear")]
    [InlineData("/prompt", "/workspace /elsewhere")]
    [InlineData("/compose", "/prompt open again")]
    [InlineData("/prompt", "/bg hidden")]
    [InlineData("/compose", "/pause")]
    [InlineData("/prompt", "first\nsecond\n# third")]
    public async Task BothAliasesSubmitOneReviewedLiteralMessage(string command, string actual)
    {
        using var f = new CliFixture();
        int launches = 0;
        var editor = Editor(seed =>
        {
            Assert.EndsWith("\n\nstart here", seed);
            launches++;
            return actual;
        });
        var result = await Run(f, editor, $"{command} start here\ny\n/quit\n");
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(1, launches);
        Assert.Contains("Send one message", result.Error);
        Assert.Contains("stored-model", result.Error);
        Assert.Equal(actual, Assert.Single(f.Requests).Messages[^1].Content);
        Assert.True(TerminalEditor.IsPrivateCommand(command + " confidential seed"));
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("exit")]
    [InlineData("secret")]
    [InlineData("clear")]
    public async Task CancellationPreservesPendingFilesAndSkillsEvenWithYes(string action)
    {
        using var f = new CliFixture();
        await f.Ok("skills", "create", "guide", "--description", "A guide", "Pending instructions.");
        string file = Path.Combine(f.Workspace, "pending.md");
        File.WriteAllText(file, "Pending file");
        var editor = Editor(_ => action switch
        {
            "clear" => "",
            "secret" => "password=private-raw",
            _ => "/quit"
        }, action == "exit" ? 9 : 0);
        string approval = action == "decline" ? "n\n" : "";
        var result = await Run(f, editor, $"/attach {file}\n/skill guide\n/prompt seed\n{approval}ordinary\n/quit\n", "--yes");
        var sent = Assert.Single(f.Requests).Messages[^1];
        Assert.Equal("pending.md", Assert.Single(sent.Attachments!).Name);
        Assert.Contains("Pending instructions.", sent.Content);
        Assert.EndsWith("ordinary", sent.Content);
        Assert.DoesNotContain("private-raw", result.Error);
        Assert.DoesNotContain("seed", sent.Content);
        if (action == "decline")
        {
            Assert.Contains("Attached • pending.md", result.Error);
            Assert.Contains("staged skill", result.Error);
            Assert.Contains("Allow once?", result.Error);
        }
        else Assert.DoesNotContain("Allow once?", result.Error);
    }

    [Fact]
    public async Task APrivateWorkspaceReferenceGetsItsOwnApprovalWithNoCommandInterpretation()
    {
        using var f = new CliFixture();
        File.WriteAllText(Path.Combine(f.Workspace, "snippet.md"), "selected excerpt");
        var editor = Editor(_ => "/quit @file:snippet.md");
        var result = await Run(f, editor, "/compose\ny\nn\n/prompt\ny\ny\n/quit\n", "--yes");
        Assert.Equal(4, result.Error.Split("Allow once?").Length - 1);
        Assert.Contains("Workspace preview declined", result.Error);
        var message = Assert.Single(f.Requests).Messages[^1];
        Assert.Contains("/quit @file:snippet.md", message.Content);
        Assert.Contains("selected excerpt", message.Content);
    }

    [Fact]
    public async Task ExistingUnsentWorkspaceDraftIsNotReplacedByTheEditor()
    {
        using var f = new CliFixture();
        File.WriteAllText(Path.Combine(f.Workspace, "snippet.md"), "keep this");
        int launches = 0;
        var result = await Run(f, Editor(_ => { launches++; return ""; }),
            "Original @file:snippet.md\nn\n/compose\n/draft\ny\n/exit\n");
        Assert.Contains("Finish your unsent /draft", result.Error);
        Assert.Equal(0, launches);
        Assert.Contains("keep this", Assert.Single(f.Requests).Messages[^1].Content);
    }

    [Fact]
    public async Task PausedAndQueuedInputsStayPendingWithoutOpeningAnEditor()
    {
        using var f = new CliFixture();
        using var other = new AgentHost(f.Profile, f.CreateProvider);
        string id = other.CreateChat("shared", f.Workspace).Id;
        int launches = 0;
        var editor = Editor(_ => { launches++; return ""; });
        var paused = await Run(f, editor, "/pause\nheld question\n/prompt\n/pause off\n/draft\n/quit\n", "-r", id);
        Assert.Contains("Finish your unsent /draft", paused.Error);
        Assert.Equal("held question", Assert.Single(f.Requests).Messages[^1].Content);
        var waiting = other.Store.EnqueueInput(id, "coming up", []);
        var queued = await Run(f, editor, "/compose\n/quit\n", "-r", id);
        Assert.Contains("Review the pending queue", queued.Error);
        Assert.Equal(waiting.Id, Assert.Single(other.Store.QueuedInputs(id)).Id);
        Assert.Equal(0, launches);
        Assert.Single(f.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnotherWindowOwnsItsSavedDraftAndCanChangeItDuringReview(bool change)
    {
        using var f = new CliFixture();
        using var other = new AgentHost(f.Profile, f.CreateProvider);
        string id = other.CreateChat("shared", f.Workspace).Id;
        other.Store.SaveDraft(id, "private draft");
        using var dialogue = new TerminalDialogue();
        var editor = Editor(seed =>
        {
            Assert.DoesNotContain("private draft", seed);
            return "Independent message";
        });
        using var output = new StringWriter();
        var app = new CliApplication(dialogue.Input, output, dialogue, true, f.CreateProvider) { Composer = editor };
        var task = app.RunAsync(["--home", f.Root, "chat", "--resume", id], f.Token);
        dialogue.Send("/prompt");
        var shown = await dialogue.ExpectAsync("Allow once?");
        Assert.DoesNotContain("private draft", shown);
        if (change) other.Store.SaveDraft(id, "new private draft");
        dialogue.Send("y", "/quit");
        Assert.Equal(0, await task.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.Equal(change ? "new private draft" : "private draft", other.Store.Get(id)!.Draft);
        if (change)
        {
            Assert.Empty(f.Requests);
            Assert.Contains("saved draft changed", dialogue.ToString());
        }
        else Assert.Equal("Independent message", Assert.Single(f.Requests).Messages[^1].Content);
    }

    [Fact]
    public async Task InterruptDropsTheEditorBeforePreviewAndLeavesTheTerminalUsable()
    {
        using var f = new CliFixture();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? path = null;
        var editor = new PromptComposer
        {
            Variable = _ => "fixture",
            Run = async (start, token) =>
            {
                path = Assert.Single(start.ArgumentList);
                ready.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return 0;
            }
        };
        using var input = new StringReader("/prompt abandoned\nnext\n/quit\n");
        using var diagnostics = new StringWriter();
        using var output = new StringWriter();
        var app = new CliApplication(input, output, diagnostics, true, f.CreateProvider) { Composer = editor };
        var running = app.RunAsync(["--home", f.Root, "chat"], f.Token);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        Assert.True(app.Interrupt());
        Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.Contains("Editor interrupted", diagnostics.ToString());
        Assert.DoesNotContain("Allow once?", diagnostics.ToString());
        Assert.Equal("next", Assert.Single(f.Requests).Messages[^1].Content);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task RedirectedInteractiveInputCannotLaunchAnEditorAndOneShotInputIsLiteral()
    {
        using var f = new CliFixture();
        int launches = 0;
        var composer = Editor(_ => { launches++; return ""; });
        using var source = new StringReader("/compose\n/quit\n");
        using var diagnostics = new StringWriter();
        using var output = new StringWriter();
        var app = new CliApplication(source, output, diagnostics, false, f.CreateProvider) { Composer = composer };
        Assert.Equal(0, await app.RunAsync(["--home", f.Root, "chat", "--interactive"], f.Token));
        Assert.Equal(0, launches);
        Assert.Contains("interactive chat prompt", diagnostics.ToString());
        Assert.Empty(f.Requests);
        await Run(f, composer, "/quit\n", "--query", "/prompt inert");
        Assert.Equal(0, launches);
        Assert.Equal("/prompt inert", Assert.Single(f.Requests).Messages[^1].Content);
    }

    private static async Task IdleAsync(Peer peer, int generation)
    {
        var request = await peer.RequestAsync("prompt.queue_snapshot");
        Assert.Equal("chat", request.Params.GetProperty("session_id").GetString());
        await peer.ResultAsync(request, new
        {
            session_id = "chat", profile_id = "default", source = "gui", execution_generation = generation,
            queue_held = false, running = false, active_admission_id = (string?)null, pending = Array.Empty<object>()
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectedCompositionIsLiteralAndDeclinePreservesTheStagedImage(bool native)
    {
        using var f = new CliFixture();
        const string image = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
        string file = Path.Combine(f.Workspace, "image.png");
        File.WriteAllBytes(file, Convert.FromBase64String(image));
        var result = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat", "--attach", file], async peer =>
        {
            if (native)
                for (int i = 0; i < 3; i++) await IdleAsync(peer, 1);
            var upload = await peer.RequestAsync("image.attach_bytes");
            Assert.Equal(image, upload.Params.GetProperty("content_base64").GetString());
            await peer.ResultAsync(upload, new { attached = true, mime = "image/png", path = "/owner/sample.png" });
            var submit = await peer.RequestAsync("prompt.submit");
            Assert.Equal("/help", submit.Params.GetProperty("text").GetString());
            Assert.Equal("/owner/sample.png", submit.Params.GetProperty("attachments")[0].GetProperty("path").GetString());
            await peer.ResultAsync(submit, new
            {
                admission_id = "next", @ref = new { profile_id = "default", session_id = "chat" }, status = "queued"
            });
            await peer.EventAsync(new
            {
                type = "message.complete", session_id = "chat", replay_epoch = "epoch", execution_generation = 2, seq = 1,
                admission_id = "next", payload = new { text = "Main reply", status = "complete" }
            });
        }, lines: "/compose\nn\n/prompt\ny\n/quit\n", queueUpdates: native, composer: Editor(_ => "/help"));
        Assert.Equal(0, result.Code);
        Assert.Contains("Main reply", result.Out);
        Assert.DoesNotContain("Type a message", result.Out);
        Assert.Equal(2, result.Error.Split("Attached • image.png").Length - 1);
    }

    [Fact]
    public async Task ConnectedCompositionRefusesChangedGenerationAndWorkspaceExpansion()
    {
        using var f = new CliFixture();
        var result = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], async peer =>
        {
            await IdleAsync(peer, 1);
            await IdleAsync(peer, 2);
            await IdleAsync(peer, 2);
        }, lines: "/prompt first\ny\n/compose second\n/exit\n", queueUpdates: true,
            composer: Editor(seed => seed.EndsWith("first") ? "first" : "@file:example.md"));
        Assert.Equal(0, result.Code);
        Assert.Contains("gateway conversation changed", result.Error);
        Assert.Contains("workspace references in a private local chat", result.Error);
    }
}
