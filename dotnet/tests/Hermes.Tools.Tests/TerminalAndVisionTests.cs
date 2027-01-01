using System.Text;
using System.Text.Json;
using Hermes.Core;
using SkiaSharp;

namespace Hermes.Tools.Tests;

public sealed class TerminalAndVisionTests : ToolFixture
{
    [Fact]
    public async Task DocumentedTerminalExampleReadsInputFromTheSelectedDirectory()
    {
        Seed("sub/input.md", "Example output\n");
        var command = OperatingSystem.IsWindows() ? "type input.md" : "cat input.md";
        var tools = new WorkspaceTools(Home, Workspace, Allow);
        var result = await Run(tools, "terminal", new { command, workdir = "sub", timeout = 15 });
        Assert.Equal(0, result.GetProperty("exit_code").GetInt32());
        Assert.Equal("Example output", result.GetProperty("output").GetString()?.Trim());
        Assert.False(result.GetProperty("timed_out").GetBoolean());
        Assert.False(result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task ARealCommandRunsFromTheApprovedDirectoryWithFilteredEnvironment()
    {
        Seed("sub/input.md", "workspace document");
        var command = OperatingSystem.IsWindows()
            ? "type input.md & if defined HERMES_TEST_SENTINEL_UNUSED echo leaked"
            : "cat input.md; if [ -n \"$HERMES_TEST_SENTINEL_UNUSED\" ]; then echo leaked; fi";
        ApprovalRequest? seen = null;
        var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            seen = request;
            return Task.FromResult(true);
        });
        var prior = Environment.GetEnvironmentVariable("HERMES_TEST_SENTINEL_UNUSED");
        try
        {
            Environment.SetEnvironmentVariable("HERMES_TEST_SENTINEL_UNUSED", "non-secret");
            var result = await Run(tools, "terminal", new { command, workdir = "sub" });
            Assert.Equal(0, result.GetProperty("exit_code").GetInt32());
            Assert.Equal("workspace document", result.GetProperty("output").GetString()?.Trim());
            Assert.NotNull(seen);
            Assert.Equal("terminal", seen.ToolName);
            Assert.Contains(command, seen.Details);
            Assert.Contains(Path.Join(Workspace, "sub"), seen.Details);
            Assert.Contains("beyond the workspace", seen.Details);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HERMES_TEST_SENTINEL_UNUSED", prior);
        }
    }

    [Fact]
    public async Task TerminalDenialCancellationAndInvalidArgumentsDoNotStartTheProcess()
    {
        const string command = "echo unapproved > should-not-exist.md";
        var denied = new WorkspaceTools(Home, Workspace, Deny);
        Assert.True((await Call(denied, "terminal", new { command })).IsError);
        var allowed = new WorkspaceTools(Home, Workspace, Allow);
        Assert.True((await Call(denied, "terminal", new { command, background = true })).IsError);
        Assert.True((await Call(allowed, "terminal", new { command, pty = true })).IsError);
        Assert.True((await Call(allowed, "terminal", new { command, workdir = ".." })).IsError);
        Assert.True((await Call(allowed, "terminal", new { command = command + "\u202E" })).IsError);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var interrupted = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            cts.Cancel();
            return Task.FromResult(true);
        });
        var call = new ToolCall("cancel", "terminal", JsonSerializer.Serialize(new { command }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => interrupted.ExecuteAsync(call, cts.Token));
        Assert.False(File.Exists(Path.Join(Workspace, "should-not-exist.md")));
    }

    [Fact]
    public async Task NonZeroExitPreservesDiagnosticOutputAndRedactsSecrets()
    {
        var tools = new WorkspaceTools(Home, Workspace, Allow);
        var command = OperatingSystem.IsWindows()
            ? "echo password=sample-command-value 1>&2 & exit /b 9"
            : "echo password=sample-command-value >&2; exit 9";
        var result = await Call(tools, "terminal", new { command });
        Assert.True(result.IsError);
        var data = JsonSerializer.Deserialize<JsonElement>(result.Content);
        Assert.Equal(9, data.GetProperty("exit_code").GetInt32());
        Assert.Contains("password=", data.GetProperty("output").GetString());
        Assert.DoesNotContain("sample-command-value", result.Content);
    }

    [Fact]
    public async Task ForegroundTimeoutDoesNotWaitForSleepingChildren()
    {
        if (OperatingSystem.IsWindows())
            return;
        var tools = new WorkspaceTools(Home, Workspace, Allow);
        var timedOut = await Call(tools, "terminal", new { command = "printf start; sleep 20; printf finish", timeout = 1 })
            .WaitAsync(TimeSpan.FromSeconds(8), Token);
        Assert.True(timedOut.IsError);
        var content = JsonSerializer.Deserialize<JsonElement>(timedOut.Content);
        Assert.True(content.GetProperty("timed_out").GetBoolean());
        Assert.Equal("start", content.GetProperty("output").GetString());
    }

    [Fact]
    public async Task CallerCancellationStopsAnActiveCommand()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var tools = new WorkspaceTools(Home, Workspace, Allow);
        var call = new ToolCall("active", "terminal", """{"command":"echo active > ready.md; sleep 20"}""");
        var running = tools.ExecuteAsync(call, cts.Token);
        var ready = Path.Join(Workspace, "ready.md");
        for (var i = 0; i < 200 && !File.Exists(ready); i++)
            await Task.Delay(20, Token);
        Assert.True(File.Exists(ready));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(8), Token));
    }

    [Fact]
    public async Task VisionRequiresAnEnabledModelAndReturnsOnlyCroppedImageBytes()
    {
        using var bitmap = new SKBitmap(7, 5);
        bitmap.Erase(SKColors.CadetBlue);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var path = Path.Join(Workspace, "sample.png");
        File.WriteAllBytes(path, [.. encoded.AsSpan(), .. "trailing-marker"u8]);
        var args = new { image_url = "sample.png", question = "What color?", region = new[] { 1, 1, 4, 3 } };
        Assert.True((await Call(new WorkspaceTools(Home, Workspace), "vision_analyze", args)).IsError);
        var tools = new WorkspaceTools(Home, Workspace, supportsVision: true);
        var result = await Call(tools, "vision_analyze", args);
        Assert.False(result.IsError, result.Content);
        var attachment = Assert.Single(result.Attachments!);
        Assert.Equal("image/png", attachment.MediaType);
        var bytes = Convert.FromBase64String(attachment.DataBase64);
        Assert.DoesNotContain("trailing-marker", Encoding.ASCII.GetString(bytes));
        using var cropped = SKBitmap.Decode(bytes);
        Assert.Equal(3, cropped.Width);
        Assert.Equal(2, cropped.Height);
        Assert.Equal(SKColors.CadetBlue, cropped.GetPixel(0, 0));
        Assert.True((await Call(tools, "vision_analyze", new { args.image_url, args.question, region = new[] { 0, 0, 999, 300 } })).IsError);
        Assert.True((await Call(tools, "vision_analyze", new { image_url = "../sample.png", args.question })).IsError);
    }
}
