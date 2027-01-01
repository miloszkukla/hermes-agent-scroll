using static Hermes.Cli.Tests.GatewayTerminalFixture;

namespace Hermes.Cli.Tests;

public sealed class GatewayBackgroundTests
{
    private const string NativeId = "bg_0123456789abcdef0123456789abcdef";
    private const string SharedId = "bg_abc123";

    private static object NativeSnapshot() => new
    {
        session_id = "chat", stored_session_id = "chat", subscription_id = "sub", replay_epoch = "epoch", authority_epoch = 3,
        last_sequence = 0, execution_generation = 1, revision = 5, running = false, prompts = Array.Empty<string>(),
        messages = Array.Empty<string>(), open_requests = Array.Empty<string>(), pending = Array.Empty<string>(),
        info = new { source = "gui", title = "Workspace chat", model = "test", cwd = "/fixture", profile_id = "default" }
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConsentDescribesTheSelectedOwnerAndRepliesStayOutOfTheMainOutput(bool native)
    {
        using var f = new CliFixture();
        using var terminal = new TerminalDialogue();
        string id = native ? NativeId : SharedId;
        string label = native ? "Review" : "Background job";
        var result = await Run(f, ["gateway", "chat", "-r", "chat"], async peer =>
        {
            terminal.Send("/bg declined", "no");
            await terminal.ExpectAsync("No request was sent.");
            terminal.Send(native ? "/review" : "/bg list tests");
            string approval = await terminal.ExpectAsync("Allow once?");
            Assert.Contains("Gateway   ", approval);
            Assert.Contains("Profile   ", approval);
            Assert.Contains("Session   \"chat\"", approval);
            if (native)
            {
                Assert.Contains("recent saved conversation", approval);
                Assert.Contains("this subscription only", approval);
                Assert.Contains("/fixture", approval);
            }
            else
            {
                Assert.Contains("Other viewers may receive", approval);
                Assert.Contains("edit files, run commands", approval);
                Assert.Contains("list tests", approval);
            }
            terminal.Send("yes");
            var request = await peer.RequestAsync("prompt.background");
            Assert.Equal(native ? "" : "list tests", request.Params.GetProperty("text").GetString());
            if (native)
            {
                Assert.Equal("review", request.Params.GetProperty("mode").GetString());
                Assert.Equal("sub", request.Params.GetProperty("subscription_id").GetString());
                await peer.ResultAsync(request, new { task_id = id, mode = "review" });
            }
            else
            {
                Assert.Equal(2, request.Params.EnumerateObject().Count());
                await peer.ResultAsync(request, new { task_id = id });
            }
            await terminal.ExpectAsync(label + " " + id + " accepted.");
            terminal.Send("/bg --list");
            await terminal.ExpectAsync(id + "   running");
            const string text = "Independent finding\npassword=private-raw\n" + Credential;
            if (native)
                await peer.EventAsync(new
                {
                    type = "background.complete", session_id = "chat", replay_epoch = "epoch", subscription_id = "sub",
                    authority_epoch = 3, payload = new { task_id = id, mode = "review", text }
                });
            else
                await peer.EventAsync(new
                {
                    type = "background.complete", session_id = "chat", replay_epoch = "epoch", seq = 1,
                    payload = new { task_id = id, text }
                });
            await terminal.ExpectAsync("Independent finding");
            terminal.Send("/bg --show " + id, "/bg --stop " + id, "/quit");
        }, snapshot: native ? NativeSnapshot() : null, background: native, dialogue: terminal);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(2, result.Error.Split("Independent finding").Length - 1);
        Assert.Contains("no longer active", result.Error);
        Assert.DoesNotContain("Independent finding", result.Out);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NativeStopIsBoundToOneJobAndMainOnlyAbandonsTheLocalWait(bool native)
    {
        using var f = new CliFixture();
        using var terminal = new TerminalDialogue();
        var result = await Run(f, ["gateway", "chat", "-r", "chat"], async peer =>
        {
            string id = native ? NativeId : SharedId;
            terminal.Send("/bg Analyze", "y");
            var request = await peer.RequestAsync("prompt.background");
            if (native)
                await peer.ResultAsync(request, new { task_id = id, mode = "background" });
            else
                await peer.ResultAsync(request, new { task_id = id });
            await terminal.ExpectAsync(id + " accepted.");
            terminal.Send("/bg --stop bg_missing", "/bg --stop " + id);
            await terminal.ExpectAsync("No matching gateway job here");
            if (native)
            {
                var cancel = await peer.RequestAsync("prompt.cancel_background");
                Assert.Equal(id, cancel.Params.GetProperty("task_id").GetString());
                Assert.Equal("chat", cancel.Params.GetProperty("session_id").GetString());
                Assert.Equal("sub", cancel.Params.GetProperty("subscription_id").GetString());
                await peer.ResultAsync(cancel, new { task_id = id, cancelled = true });
                await terminal.ExpectAsync("accepted the stop");
                await terminal.ExpectAsync("cancelled by the gateway");
            }
            else
            {
                await terminal.ExpectAsync("No stop was sent to the owner.");
                await terminal.ExpectAsync("The gateway may continue.");
            }
            terminal.Send("/quit");
        }, snapshot: native ? NativeSnapshot() : null, background: native, dialogue: terminal);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(native, result.Error.Contains("cancelled by the gateway", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MainReviewAndInvalidInputsAreRejectedBeforeAnyRequest()
    {
        using var f = new CliFixture();
        var result = await Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/review never forward\n/bg @file:guide.md\n/bg password=private-raw\n/bg --list\n/quit\n");
        Assert.Contains("does not support", result.Error);
        Assert.Contains("text only", result.Error);
        Assert.Contains("sensitive text", result.Error);
        Assert.Contains("No background jobs", result.Error);
        Assert.DoesNotContain("Allow once?", result.Error);
    }

    [Fact]
    public async Task AnUnsupportedOwnerNeverReceivesAnImplicitFallbackPrompt()
    {
        using var f = new CliFixture();
        using var terminal = new TerminalDialogue();
        var result = await Run(f, ["gateway", "chat", "-r", "chat"], async peer =>
        {
            terminal.Send("/bg task", "yes");
            var request = await peer.RequestAsync("prompt.background");
            await peer.SendAsync(new
            {
                jsonrpc = "2.0", id = request.Id, error = new { code = -32601, message = "private-raw" }
            });
            await terminal.ExpectAsync("unsupported by this gateway");
            terminal.Send("/bg try again", "/quit");
        }, dialogue: terminal);
        Assert.Equal(1, result.Error.Split("Allow once?").Length - 1);
        Assert.Contains("does not support", result.Error);
        Assert.Empty(result.Out);
    }
}
