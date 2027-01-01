using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Hermes.Gateway.Tests;

/// <summary>A loopback server exercising the actual WebSocket upgrade, not a mock of the RPC client.</summary>
internal sealed class TestGateway : IAsyncDisposable
{
    readonly WebApplication _app;
    readonly Channel<Peer> _connections = Channel.CreateUnbounded<Peer>();
    readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));

    readonly string _prefix;
    public Uri BaseUrl => new(_app.Urls.Single() + _prefix + "/");
    public Uri Endpoint => new(_app.Urls.Single().Replace("http://", "ws://") + _prefix + "/api/ws");

    TestGateway(Action<WebApplication>? configure, string prefix, bool ipv6)
    {
        _prefix = prefix;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(server => server.Listen(ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.UseWebSockets();
        configure?.Invoke(_app);
        _app.Map(prefix + "/api/ws", async (HttpContext context) =>
        {
            var protocols = context.WebSockets.WebSocketRequestedProtocols;
            using var socket = await context.WebSockets.AcceptWebSocketAsync("hermes-gateway-v1");
            var peer = new Peer(socket, _stop.Token);
            peer.Protocols = protocols.ToArray();
            peer.Query = context.Request.QueryString.Value;
            await _connections.Writer.WriteAsync(peer, _stop.Token);
            await peer.ReadAsync();
        });
    }

    public static async Task<TestGateway> StartAsync(Action<WebApplication>? configure = null, string prefix = "", bool ipv6 = false)
    {
        var server = new TestGateway(configure, prefix, ipv6);
        await server._app.StartAsync(server._stop.Token);
        return server;
    }

    public async Task<Peer> ConnectAsync(GatewayClient client)
    {
        var task = client.ConnectAsync(Endpoint, "unit-ticket", _stop.Token);
        var peer = await HandshakeAsync("unit-ticket");
        await task;
        return peer;
    }

    public async Task<Peer> HandshakeAsync(string ticket, string profile = "default", bool accept = true,
        bool contextBudget = false, bool transcriptPaging = false, string instance = "instance", bool subagents = false,
        bool sideQuestions = false, bool queueUpdates = false, bool background = false, bool review = true,
        bool selection = false, bool discard = false)
    {
        var peer = await _connections.Reader.ReadAsync(_stop.Token);
        Assert.Equal(["hermes-gateway-v1", "hermes-gateway-ticket." + ticket], peer.Protocols);
        Assert.True(string.IsNullOrEmpty(peer.Query));
        await peer.EventAsync(new
        {
            type = "gateway.ready",
            payload = new { session_authority = true, replay_epoch = "host-process", reply_surface = true, replay_paging = true }
        });
        var describe = await peer.RequestAsync("runtime.describe");
        await peer.ResultAsync(describe, new
        {
            profile_id = profile, instance_id = instance,
            capabilities = new[] { "session-list-picker-v1", "client-identity-v1", "session-client-v1" }
                .Concat(contextBudget ? ["dotnet-session-context-budget-v1"] : Array.Empty<string>())
                .Concat(transcriptPaging ? ["session-transcript-v1"] : Array.Empty<string>())
                .Concat(subagents ? ["dotnet-session-subagents-v1"] : Array.Empty<string>())
                .Concat(sideQuestions ? ["dotnet-session-btw-v1"] : Array.Empty<string>())
                .Concat(queueUpdates ? ["dotnet-session-queue-v1"] : Array.Empty<string>())
                .Concat(discard ? ["dotnet-session-discard-v1"] : Array.Empty<string>())
                .Concat(background ? ["dotnet-session-background-v1"] : Array.Empty<string>())
                .Concat(background && review ? ["dotnet-session-review-v1"] : Array.Empty<string>())
                .Concat(selection ? ["dotnet-session-selection-v1"] : Array.Empty<string>())
        });
        if (accept)
        {
            var capabilities = await peer.RequestAsync("client.capabilities");
            Assert.True(capabilities.Params.GetProperty("server_requests").GetBoolean());
            Assert.Equal(contextBudget, capabilities.Params.TryGetProperty("context_budget", out var budget));
            if (contextBudget) Assert.True(budget.GetBoolean());
            Assert.Equal("desktop", capabilities.Params.GetProperty("client").GetProperty("kind").GetString());
            await peer.ResultAsync(capabilities, new { server_requests = new[] { "approval", "clarify" } });
        }
        return peer;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _app.DisposeAsync();
        _stop.Dispose();
    }
}

internal sealed record Request(JsonElement Id, JsonElement Params);

internal sealed class Peer(WebSocket socket, CancellationToken token)
{
    readonly Channel<JsonElement> _frames = Channel.CreateUnbounded<JsonElement>();
    readonly SemaphoreSlim _send = new(1, 1);

    public string[] Protocols { get; set; } = [];
    public string? Query { get; set; }

    public async Task ReadAsync()
    {
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                using var buffer = new MemoryStream();
                var bytes = new byte[4096];
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(bytes.AsMemory(), token);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;
                    buffer.Write(bytes, 0, result.Count);
                }
                while (!result.EndOfMessage);
                await _frames.Writer.WriteAsync(JsonSerializer.Deserialize<JsonElement>(buffer.ToArray()), token);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException) { }
        finally
        {
            _frames.Writer.TryComplete();
            // The client may close as soon as it receives a reply, before Kestrel's final flush completes.
            // Keep the upgraded response alive until that send returns.
            await _send.WaitAsync(CancellationToken.None);
            _send.Release();
        }
    }

    public async Task<Request> RequestAsync(string method)
    {
        var frame = await ReadFrameAsync();
        Assert.Equal("2.0", frame.GetProperty("jsonrpc").GetString());
        Assert.Equal(method, frame.GetProperty("method").GetString());
        return new Request(frame.GetProperty("id"), frame.GetProperty("params"));
    }

    public async Task<JsonElement> ReadFrameAsync() => await _frames.Reader.ReadAsync(token);

    public async Task SendAsync(object frame)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(frame);
        // Every frame is deliberately fragmented. This exercises the wire parser and UTF-8 boundaries.
        var split = data.Length / 2;
        await _send.WaitAsync(token);
        try
        {
            await socket.SendAsync(data.AsMemory(0, split), WebSocketMessageType.Text, false, token);
            await socket.SendAsync(data.AsMemory(split), WebSocketMessageType.Text, true, token);
        }
        finally { _send.Release(); }
    }

    public Task ResultAsync(Request request, object result) =>
        SendAsync(new { jsonrpc = "2.0", id = request.Id, result });

    public Task EventAsync(object parameters) =>
        SendAsync(new { jsonrpc = "2.0", method = "event", @params = parameters });

    public Task ReplySnapshotAsync(Request request, int sequence = 0, string epoch = "epoch", int generation = 1,
        object[]? prompts = null, object[]? requests = null, object[]? messages = null, int revision = 5) =>
        ResultAsync(request, new
        {
            session_id = "chat", stored_session_id = "chat", subscription_id = "sub", replay_epoch = epoch,
            last_sequence = sequence, execution_generation = generation, revision, running = false, prompts = prompts ?? [],
            open_requests = requests ?? [], messages = messages ?? [], pending = Array.Empty<string>(),
            info = new { title = "A conversation", model = "test", cwd = "/tmp", profile_id = "default" }
        });

    public async Task<GatewaySnapshot> MountAsync(GatewayClient client, int sequence = 0,
        object[]? prompts = null, object[]? requests = null, object[]? messages = null)
    {
        var call = client.ResumeAsync("chat", token);
        var resume = await RequestAsync("session.resume");
        Assert.Equal("desktop", resume.Params.GetProperty("source").GetString());
        await ReplySnapshotAsync(resume, sequence, prompts: prompts, requests: requests, messages: messages);
        return await call;
    }

    public void Abort() => socket.Abort();
}
