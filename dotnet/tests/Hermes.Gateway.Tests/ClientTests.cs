using System.Text.Json;
using System.Threading.Channels;
using Hermes.Core;

namespace Hermes.Gateway.Tests;

public sealed class ClientTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LocalAttachUsesCliProfileAndPrivateTicketWithoutPassingThroughShell()
    {
        if (OperatingSystem.IsWindows())
            return;
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var sandbox = Directory.CreateTempSubdirectory("Hermes test ");
        var path = Path.Combine(sandbox.FullName, "hermes");
        var grant = JsonSerializer.Serialize(new
        {
            url = server.Endpoint.AbsoluteUri, ticket = "local-grant", protocol = "hermes-gateway-v1",
            protocols = new[] { "hermes-gateway-v1", "hermes-gateway-ticket.local-grant" },
            endpoint = new
            {
                api_origin = server.Endpoint.GetLeftPart(UriPartial.Authority).Replace("ws://", "http://"),
                profile_id = "default", instance_id = "instance"
            }
        });
        await File.WriteAllTextAsync(path, $"""
            #!/bin/sh
            [ "$*" = "--profile sandbox gateway attach --json --start" ] || exit 1
            printf '%s\n' '{grant}'

            """, Token);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var task = client.ConnectLocalAsync(path, "sandbox", cancellationToken: Token);
        await server.HandshakeAsync("local-grant");
        await task;
        Assert.True(client.IsConnected);
        Assert.Equal("default", client.ProfileId);
        Assert.Equal("instance", client.InstanceId);
        sandbox.Delete(true);
    }

    [Theory]
    [InlineData("ws://example.invalid/api/ws", "ticket")]
    [InlineData("wss://example.invalid/api/ws?ticket=other", "ticket")]
    [InlineData("wss://user@example.invalid/api/ws", "ticket")]
    [InlineData("wss://example.invalid/api/ws", "not a valid ticket")]
    [InlineData("http://127.0.0.1/api/ws", "ticket")]
    public async Task RejectsUnsafeAddressesAndInvalidTicketsBeforeDialing(string url, string ticket)
    {
        await using var client = new GatewayClient();
        var error = await Assert.ThrowsAsync<ArgumentException>(() => client.ConnectAsync(new Uri(url), ticket, Token));
        Assert.DoesNotContain("not a valid ticket", error.ToString());
    }

    [Fact]
    public async Task SessionListMergesBothFeedsPagesAndKeepsLiveIdentity()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var list = client.ListAsync("gateway", Token);
        var live = await peer.RequestAsync("session.list");
        Assert.Equal("live", live.Params.GetProperty("scope").GetString());
        Assert.True(live.Params.GetProperty("picker").GetBoolean());
        Assert.False(live.Params.TryGetProperty("query", out _));
        await peer.ResultAsync(live, new
        {
            sessions = new[]
            {
                new { session_id = "a", title = "Gateway chat", message_count = 2, running = true },
                new { session_id = "b", title = "Unrelated", message_count = 1, running = false }
            }
        });
        var stored = await peer.RequestAsync("session.list");
        Assert.Equal("stored", stored.Params.GetProperty("scope").GetString());
        Assert.Equal("gateway", stored.Params.GetProperty("query").GetString());
        await peer.ResultAsync(stored, new
        {
            sessions = new[] { new { session_id = "a", title = "Stale gateway title", message_count = 1 } },
            next_cursor = "page-2"
        });
        var page = await peer.RequestAsync("session.list");
        Assert.Equal("page-2", page.Params.GetProperty("cursor").GetString());
        await peer.ResultAsync(page, new
        {
            sessions = new[] { new { session_id = "c", title = "Pinned gateway", message_count = 1, pinned = true } }
        });
        var result = await list;
        Assert.Equal(["c", "a"], result.Select(x => x.Id));
        Assert.Equal("Gateway chat", result[1].Title);
        Assert.True(result[1].IsRunning);
    }

    [Fact]
    public async Task CreationSubmissionAndStopUseDistinctFencedIdentities()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += item => events.Writer.TryWrite(item);
        var create = client.CreateAsync("/work", "mock", "create-key", Token);
        var sent = await peer.RequestAsync("session.create");
        Assert.Equal("gui", sent.Params.GetProperty("source").GetString());
        Assert.Equal("/work", sent.Params.GetProperty("cwd").GetString());
        Assert.Equal("mock", sent.Params.GetProperty("model").GetString());
        Assert.Equal("create-key", sent.Params.GetProperty("request_id").GetString());
        await peer.ReplySnapshotAsync(sent);
        var snapshot = await create;
        var submit = client.SubmitAsync(snapshot.Id, "first", "input-key", Token);
        var input = await peer.RequestAsync("prompt.submit");
        Assert.Equal("input-key", input.Params.GetProperty("submission_id").GetString());
        Assert.Equal("desktop", input.Params.GetProperty("surface").GetString());
        await peer.ResultAsync(input, new
        {
            admission_id = "receipt-key", @ref = new { profile_id = "default", session_id = snapshot.Id }, status = "queued"
        });
        var receipt = await submit;
        Assert.Equal("input-key", receipt.SubmissionId);
        Assert.Equal("receipt-key", receipt.AdmissionId);
        await peer.EventAsync(new
        {
            type = "message.start", session_id = "chat", replay_epoch = "epoch", execution_generation = 2, seq = 1,
            admission_id = "receipt-key", payload = new { user_text = "first" }
        });
        var item = await events.Reader.ReadAsync(Token);
        Assert.Equal("receipt-key", item.ReceiptId);
        Assert.Equal("first", item.Text);
        var stop = client.InterruptAsync(snapshot.Id, Token);
        var interrupt = await peer.RequestAsync("session.interrupt");
        Assert.Equal(2, interrupt.Params.GetProperty("execution_generation").GetInt64());
        await peer.ResultAsync(interrupt, new { execution_state = "idle" });
        await stop;
    }

    [Theory]
    [InlineData("other", "default")]
    [InlineData("chat", "other")]
    public async Task ForeignReceiptsNeverAcknowledgeAQueuedTurn(string sessionId, string profileId)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var submit = client.SubmitAsync("chat", "test", cancellationToken: Token);
        var input = await peer.RequestAsync("prompt.submit");
        await peer.ResultAsync(input, new
        {
            admission_id = "receipt", @ref = new { profile_id = profileId, session_id = sessionId }, status = "queued"
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => submit);
    }

    [Fact]
    public async Task RpcCancellationAndOutOfOrderResponsesKeepOtherRequestsAlive()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var first = client.RequestAsync("ping", cancellationToken: cancel.Token);
        var a = await peer.RequestAsync("ping");
        var second = client.RequestAsync("ping", cancellationToken: Token);
        var b = await peer.RequestAsync("ping");
        var third = client.RequestAsync("ping", cancellationToken: Token);
        var c = await peer.RequestAsync("ping");
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await peer.ResultAsync(c, new { pong = 3 });
        await peer.ResultAsync(a, new { pong = 1 });
        await peer.ResultAsync(b, new { pong = 2 });
        Assert.Equal(2, (await second).GetProperty("pong").GetInt32());
        Assert.Equal(3, (await third).GetProperty("pong").GetInt32());
    }

    [Fact]
    public async Task RefusalsExposeOnlyBoundedReasonCodes()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var call = client.RequestAsync("test", cancellationToken: Token);
        var request = await peer.RequestAsync("test");
        await peer.SendAsync(new
        {
            jsonrpc = "2.0", id = request.Id,
            error = new { code = 4001, message = "private diagnostics", data = new { reason = "invalid_params" } }
        });
        var error = await Assert.ThrowsAsync<GatewayRpcException>(() => call);
        Assert.Equal(4001, error.Code);
        Assert.Equal("invalid_params", error.Message);
        Assert.DoesNotContain("private diagnostics", error.ToString());
    }

    [Fact]
    public async Task UploadedImagesUseTheReturnedGatewayPathOnly()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var send = client.SubmitImagesAsync("chat", "", [new ChatAttachment("image.png", "image/png", "aW1hZ2U=")],
            "message", Token);
        var upload = await peer.RequestAsync("image.attach_bytes");
        Assert.Equal("aW1hZ2U=", upload.Params.GetProperty("content_base64").GetString());
        await peer.ResultAsync(upload, new { attached = true, mime = "image/png", path = "/gateway/verified.png" });
        var submit = await peer.RequestAsync("prompt.submit");
        Assert.Equal("/gateway/verified.png", submit.Params.GetProperty("attachments")[0].GetProperty("path").GetString());
        await peer.ResultAsync(submit, new
        {
            admission_id = "receipt", @ref = new { profile_id = "default", session_id = "chat" }, status = "queued"
        });
        Assert.Equal("receipt", (await send).AdmissionId);
    }
}
