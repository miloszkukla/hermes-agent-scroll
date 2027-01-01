using Hermes.Gateway.Tests;
using Microsoft.AspNetCore.Builder;

namespace Hermes.Cli.Tests;

internal static class GatewayTerminalFixture
{
    internal const string Credential = "private-remote-credential";

    internal static async Task<CliResult> Run(CliFixture f, string[] command, Func<Peer, Task> respond,
        bool native = false, string? lines = null, bool queueUpdates = false, object? snapshot = null,
        bool background = false, TerminalDialogue? dialogue = null, PromptComposer? composer = null,
        bool selection = false, Func<Peer, Task>? start = null, bool discard = false)
    {
        await using var server = await TestGateway.StartAsync(app =>
        {
            app.MapGet("/api/status", () => new
            {
                version = "0.19.1", gateway_running = true, auth_required = true,
                auth_providers = new[] { "session-token" }, auth_flows = new[] { "cookie" }
            });
            app.MapPost("/api/auth/ws-ticket", () => new { ticket = "terminal-ticket", ttl_seconds = 30 });
        });
        using var source = dialogue?.Input ?? new StringReader(lines ?? "");
        using var output = new StringWriter();
        using var diagnostics = dialogue ?? new StringWriter();
        bool interactive = lines != null || dialogue != null;
        var app = new CliApplication(source, output, diagnostics, interactive, f.CreateProvider)
        {
            Composer = composer ?? new(),
            RemoteVariable = name => name == "HERMES_REMOTE_SESSION_TOKEN" ? Credential : null
        };
        var task = app.RunAsync(["--home", f.Root, .. command, "--remote", server.BaseUrl.AbsoluteUri], f.Token);
        var handshake = server.HandshakeAsync("terminal-ticket", transcriptPaging: false, subagents: native,
            queueUpdates: queueUpdates, background: background, selection: selection, discard: discard);
        if (await Task.WhenAny(task, handshake) == task) Assert.Fail("Unexpected early exit. " + diagnostics);
        var peer = await handshake.WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        if (start != null) await start(peer);
        else
        {
            var mount = await peer.RequestAsync("session.resume");
            Assert.Equal("chat", mount.Params.GetProperty("session_id").GetString());
            if (!interactive || command is ["sessions" or "session", "discard", ..])
                Assert.True(mount.Params.GetProperty("omit_messages").GetBoolean());
            if (snapshot != null) await peer.ResultAsync(mount, snapshot);
            else await peer.ReplySnapshotAsync(mount);
        }
        await respond(peer);
        var result = new CliResult(await task.WaitAsync(TimeSpan.FromSeconds(10), f.Token), output.ToString(), diagnostics.ToString());
        Assert.DoesNotContain(Credential, result.Out + result.Error);
        Assert.DoesNotContain("private-raw", result.Out + result.Error);
        Assert.Empty(f.Requests);
        return result;
    }
}
