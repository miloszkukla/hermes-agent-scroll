using System.Text;
using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class TerminalClipboardTests
{
    private const string Pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    private const string Refusal = "idle, attended private terminal";

    private const string Fake = """
        #!/bin/sh
        printf '%s\n' "$@" > "$0.args"
        printf '%s' "$DISPLAY" > "$0.display"
        printf '1' >> "$0.calls"
        [ -z "$HOME$OPENAI_API_KEY$SSH_AUTH_SOCK$DOTNET_ROOT$LD_PRELOAD" ] || exit 23
        if [ "$5" = "-i" ]; then
            /bin/cat > "$0.text"
        else
            /bin/cat "$0.png"
        fi
        """;

    private static string Helper(CliFixture f, string script = Fake)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var file = Path.Combine(f.Root, "xclip fixture");
        File.WriteAllText(file, script.ReplaceLineEndings("\n") + "\n");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return file;
    }

    private static TerminalClipboard Fixture(string helper, double seconds = 5) =>
        TerminalClipboard.ForX11Fixture(helper, ":54321.1", timeout: TimeSpan.FromSeconds(seconds));

    private static async Task<CliResult> Run(CliFixture f, string helper, string lines, params string[] args)
    {
        using var source = new StringReader(lines + "\n/quit\n");
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var app = new CliApplication(source, output, diagnostics, true, f.CreateProvider) { Clipboard = Fixture(helper) };
        int code = await app.RunAsync(["--home", f.Root, "chat", .. args], f.Token);
        return new(code, output.ToString(), diagnostics.ToString());
    }

    [Theory]
    [InlineData("/copy", 2)]
    [InlineData("/copy 1", 1)]
    [InlineData("/COPY 2", 2)]
    public async Task CopiesExactSelectedResponseOverStdinWithoutFormattingOrReasoning(string command, int number)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new CliFixture();
        var helper = Helper(f);
        string[] replies = ["  **Raw** $HOME\n  text λ 😃  \n", "line 1\nline 2\n"];
        f.Answer = (_, _) => Task.FromResult(new ChatMessage("assistant", replies[f.Requests.Count - 1], Reasoning: "private"));
        var run = await Run(f, helper, "first\nsecond\n" + command);
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(2, f.Requests.Count);
        Assert.Contains("Copied assistant reply " + number, run.Error);
        Assert.Equal(Encoding.UTF8.GetBytes(replies[number - 1]), await File.ReadAllBytesAsync(helper + ".text", f.Token));
        Assert.Equal(["-selection", "clipboard", "-t", "UTF8_STRING", "-i"], await File.ReadAllLinesAsync(helper + ".args", f.Token));
        Assert.Equal(":54321.1", await File.ReadAllTextAsync(helper + ".display", f.Token));
        Assert.Equal("1", await File.ReadAllTextAsync(helper + ".calls", f.Token));
    }

    [Theory]
    [InlineData("/copy 0")]
    [InlineData("/copy -1")]
    [InlineData("/copy +1")]
    [InlineData("/copy 99999999999999999999")]
    [InlineData("/copy 2")]
    [InlineData("/copy 1 2")]
    [InlineData("/copy private-marker")]
    [InlineData("/paste private-marker")]
    [InlineData("/paste --yes")]
    public async Task BadArgumentsNeverInvokeAHelperOrLeakArguments(string command)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new CliFixture();
        string helper = Helper(f);
        var run = await Run(f, helper, "seed\n" + command);
        Assert.True(run.Code == 0, run.Error);
        Assert.Single(f.Requests);
        Assert.DoesNotContain("private-marker", run.Out + run.Error);
        Assert.False(File.Exists(helper + ".calls"));
    }

    [Fact]
    public async Task EmptyChatAndAutomaticConfirmationNeverRunHelpers()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new CliFixture();
        string helper = Helper(f);
        var empty = await Run(f, helper, "/copy");
        Assert.Contains("No assistant reply", empty.Error);
        var yes = await Run(f, helper, "/copy\n/paste", "--yes");
        Assert.Contains(Refusal, yes.Error);
        Assert.False(File.Exists(helper + ".calls"));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task PasteDecodesOnlyPixelsAndStagesOnceUntilAnExplicitTurn()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new CliFixture();
        f.Profile.Save(f.Profile.Load() with { Vision = true });
        string helper = Helper(f);
        await File.WriteAllBytesAsync(helper + ".png", [.. Convert.FromBase64String(Pixel), .. "private trailer"u8], f.Token);
        var pending = await Run(f, helper, "/paste");
        Assert.Contains("Staged clipboard image • clipboard.png", pending.Error);
        Assert.Contains("bytes • 1 attached", pending.Error);
        Assert.Empty(f.Requests);
        var run = await Run(f, helper, "/paste\nwhat is this?\nnext");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(2, f.Requests.Count);
        var message = f.Requests[0].Messages.Last(m => m.Role == "user");
        Assert.Equal("what is this?", message.Content);
        var image = Assert.Single(message.Attachments!);
        Assert.Equal("clipboard.png", image.Name);
        Assert.Equal("image/png", image.MediaType);
        var png = Convert.FromBase64String(image.DataBase64);
        Assert.Equal("image/png", Attachments.MediaType(png));
        Assert.DoesNotContain("private trailer", Encoding.UTF8.GetString(png));
        Assert.Empty(f.Requests[1].Messages.Last(m => m.Role == "user").Attachments ?? []);
        Assert.Equal(["-selection", "clipboard", "-t", "image/png", "-o"], await File.ReadAllLinesAsync(helper + ".args", f.Token));
        Assert.Equal("11", await File.ReadAllTextAsync(helper + ".calls", f.Token));
    }

    [Fact]
    public async Task CapacityCheckedBeforeReadingAndDetachStartsAFreshMessage()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new CliFixture();
        string helper = Helper(f);
        await File.WriteAllBytesAsync(helper + ".png", Convert.FromBase64String(Pixel), f.Token);
        var lines = string.Concat(Enumerable.Repeat("/paste\n", Attachments.Limit + 1));
        var run = await Run(f, helper, lines + "/detach\nplain");
        Assert.Contains("Attachment limit reached", run.Error);
        Assert.Equal(new string('1', Attachments.Limit), await File.ReadAllTextAsync(helper + ".calls", f.Token));
        Assert.Empty(Assert.Single(f.Requests).Messages.Last(m => m.Role == "user").Attachments ?? []);
    }

    [Theory]
    [InlineData("text")]
    [InlineData("oversized")]
    [InlineData("truncated")]
    [InlineData("empty")]
    public async Task FailedPasteDoesNotLeakTextOrChangeCurrentDraft(string mode)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new CliFixture();
        string helper = Helper(f);
        byte[] data = mode switch
        {
            "text" => "untrusted clipboard secret"u8.ToArray(),
            "oversized" => new byte[Attachments.MaxFileBytes + 1],
            "truncated" => Convert.FromBase64String(Pixel)[..22],
            _ => []
        };
        await File.WriteAllBytesAsync(helper + ".png", data, f.Token);
        string prior = Path.Combine(f.Root, "prior.md");
        await File.WriteAllTextAsync(prior, "prior draft", f.Token);
        var run = await Run(f, helper, $"/attach {prior}\n/paste\nquestion");
        Assert.DoesNotContain("untrusted clipboard", run.Out + run.Error);
        Assert.DoesNotContain("Staged clipboard image", run.Error);
        var message = Assert.Single(f.Requests).Messages.Last(m => m.Role == "user");
        Assert.Equal("prior.md", Assert.Single(message.Attachments!).Name);
    }

    [Fact]
    public async Task SwitchingChatsLeavesTheStagedImageBehindUntilItsOriginalDraftIsRestored()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new CliFixture();
        f.Profile.Save(f.Profile.Load() with { Vision = true });
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var source = host.Sessions.New("Original", f.Workspace);
        string helper = Helper(f);
        await File.WriteAllBytesAsync(helper + ".png", Convert.FromBase64String(Pixel), f.Token);
        var run = await Run(f, helper, $"/paste\n/new Separate\nNo file\n/resume {source.Id}\n/draft\nSend it", "-r", source.Id);
        Assert.Contains("Use /draft to restore", run.Error);
        Assert.Equal(2, f.Requests.Count);
        Assert.Empty(f.Requests[0].Messages.Last(m => m.Role == "user").Attachments ?? []);
        Assert.Equal("clipboard.png", Assert.Single(f.Requests[1].Messages.Last(m => m.Role == "user").Attachments!).Name);
        Assert.Equal("1", await File.ReadAllTextAsync(helper + ".calls", f.Token));
    }

    [Fact]
    public async Task OnlyAnExplicitQueueSubmissionStoresTheStagedImage()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new CliFixture();
        f.Profile.Save(f.Profile.Load() with { Vision = true });
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var id = host.Sessions.New("Original", f.Workspace).Id;
        host.Store.EnqueueInput(id, "first", []);
        string helper = Helper(f);
        await File.WriteAllBytesAsync(helper + ".png", Convert.FromBase64String(Pixel), f.Token);
        await Run(f, helper, "/paste", "-r", id);
        Assert.Single(host.Store.QueuedInputs(id));
        await Run(f, helper, "/paste\n/q add examine", "-r", id);
        var queued = host.Store.QueuedInputs(id);
        Assert.Equal(2, queued.Count);
        Assert.Equal("clipboard.png", Assert.Single(queued[1].FileNames));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task NoClipboardFromQueuedCommandsOrGateway()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new CliFixture();
        string helper = Helper(f);
        const string input = "/q /paste\n/steer /copy 2\n/queue edit 1 /paste\n";
        var local = await Run(f, helper, input);
        Assert.Contains(Refusal, local.Error);
        Assert.False(File.Exists(helper + ".calls"));
        var connected = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/copy\n/paste\n/q /copy 2\n/steer /paste\n/exit\n");
        Assert.True(connected.Code == 0, connected.Error);
        Assert.Equal(4, connected.Error.Split(Refusal).Length - 1);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/copy")]
    [InlineData("/COPY 1")]
    [InlineData("/paste")]
    [InlineData("/q /copy")]
    [InlineData("/q edit 1 /paste")]
    [InlineData("/steer /paste")]
    public async Task ControlsStayOutOfHistoryAndAutomatedDispatch(string command)
    {
        using var f = new CliFixture();
        Assert.True(TerminalEditor.IsPrivateCommand(command));
        foreach (var run in new[]
        {
            await f.Run("chat", "-z", command),
            await f.RunWith(command + "\n", false, "chat"),
            await f.RunWith(command + "\n", false, "batch"),
            await f.RunWith(command + "\n/quit\n", false, "chat", "--interactive"),
        })
        {
            Assert.DoesNotContain("Copied assistant", run.Error);
            Assert.DoesNotContain("Staged clipboard", run.Error);
        }
        Assert.Empty(f.Requests);
    }

    [Fact]
    public void ClipboardCommandsAppearOnlyInPrivateTerminalHelp()
    {
        foreach (string command in new[] { "/copy", "/paste" })
        {
            Assert.Contains(TerminalCatalog.BuiltIns(TerminalSurface.Private), row => row.Name == command);
            Assert.DoesNotContain(TerminalCatalog.BuiltIns(TerminalSurface.Local), row => row.Name == command);
            Assert.DoesNotContain(TerminalCatalog.BuiltIns(TerminalSurface.Connected), row => row.Name == command);
        }
    }
}
