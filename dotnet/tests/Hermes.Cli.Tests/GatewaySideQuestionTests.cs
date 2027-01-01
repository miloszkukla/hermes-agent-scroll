using static Hermes.Cli.Tests.GatewayTerminalFixture;

namespace Hermes.Cli.Tests;

public sealed class GatewaySideQuestionTests
{
    [Fact]
    public async Task GatewaySideQuestionLeavesTheStagedImageAndSubmissionForTheNextMainTurn()
    {
        using var f = new CliFixture();
        const string image = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
        string file = Path.Combine(f.Workspace, "sample.png");
        await File.WriteAllBytesAsync(file, Convert.FromBase64String(image), f.Token);
        var result = await Run(f, ["gateway", "chat", "-r", "chat", "--attach", file], async peer =>
        {
            var side = await peer.RequestAsync("prompt.btw");
            Assert.Equal("chat", side.Params.GetProperty("session_id").GetString());
            Assert.Equal("Why?", side.Params.GetProperty("text").GetString());
            Assert.False(side.Params.TryGetProperty("attachments", out _));
            await peer.ResultAsync(side, new { task_id = "btw_sample" });
            await peer.EventAsync(new
            {
                type = "btw.complete", session_id = "chat", replay_epoch = "epoch", seq = 1,
                payload = new { task_id = "btw_sample", question = "Why?", text = "Answer " + Credential + "\npassword=private-raw" }
            });
            var upload = await peer.RequestAsync("image.attach_bytes");
            Assert.Equal(image, upload.Params.GetProperty("content_base64").GetString());
            await peer.ResultAsync(upload, new { attached = true, mime = "image/png", path = "/owner/sample.png" });
            var submit = await peer.RequestAsync("prompt.submit");
            Assert.Equal("Next", submit.Params.GetProperty("text").GetString());
            Assert.Equal("/owner/sample.png", submit.Params.GetProperty("attachments")[0].GetProperty("path").GetString());
            await peer.ResultAsync(submit, new
            {
                admission_id = "next", @ref = new { profile_id = "default", session_id = "chat" }, status = "queued"
            });
            await peer.EventAsync(new
            {
                type = "message.complete", session_id = "chat", replay_epoch = "epoch", execution_generation = 1, seq = 2,
                admission_id = "next", payload = new { text = "Main reply", status = "complete" }
            });
        }, lines: "/btw Why?\nNext\n/quit\n");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("Other clients", result.Error);
        Assert.Contains("Side answer", result.Error);
        Assert.Contains("Answer ", result.Error);
        Assert.DoesNotContain("Side answer", result.Out);
        Assert.Contains("Main reply", result.Out);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefusalsAndFailedCompletionsNeverResubmitOrRevealGatewayErrors(bool refused)
    {
        using var f = new CliFixture();
        var result = await Run(f, ["chat", "--gateway", "-r", "chat"], async peer =>
        {
            var request = await peer.RequestAsync("prompt.btw");
            if (refused)
            {
                await peer.SendAsync(new
                {
                    jsonrpc = "2.0", id = request.Id, error = new { code = -32601, message = "private-raw" }
                });
            }
            else
            {
                await peer.ResultAsync(request, new { task_id = "btw_example" });
                await peer.EventAsync(new
                {
                    type = "btw.complete", session_id = "chat", replay_epoch = "epoch", seq = 1,
                    payload = new { task_id = "btw_example", question = "Why?", text = "error: private-raw" }
                });
            }
        }, lines: "/btw Why?\n/quit\n");
        Assert.Equal(0, result.Code);
        Assert.Contains(refused ? "does not support" : "unavailable", result.Error);
        Assert.DoesNotContain("Side answer", result.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task GatewayReferencesAndSensitiveTextNeverBecomeFileReadsOrPromptRequests()
    {
        using var f = new CliFixture();
        var result = await Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: $"/btw\n/btw @file:notes.md\n/btw @folder:docs\n/btw {Credential}\n/btw --cancel\n/quit\n");
        Assert.Equal(0, result.Code);
        Assert.Contains("Use /btw QUESTION", result.Error);
        Assert.Contains("text only", result.Error);
        Assert.Contains("sensitive text", result.Error);
        Assert.Contains("No side question", result.Error);
        Assert.Empty(f.Requests);
    }
}
