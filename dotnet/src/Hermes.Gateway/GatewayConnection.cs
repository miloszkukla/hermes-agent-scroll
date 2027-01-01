using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Hermes.Gateway;

/// <summary>One ticket, one WebSocket, one reader. Event handling never blocks an RPC reply.</summary>
internal sealed class GatewayConnection : IAsyncDisposable
{
    internal const string Protocol = "hermes-gateway-v1";
    internal const string TicketPrefix = "hermes-gateway-ticket.";
    const int FrameLimit = 8 * 1024 * 1024;
    const int BacklogLimit = 16 * 1024 * 1024;

    static readonly JsonSerializerOptions Wire = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    readonly ClientWebSocket _socket = new();
    readonly SocketsHttpHandler _handler = new() { AllowAutoRedirect = false, UseProxy = false, UseCookies = false };
    readonly HttpMessageInvoker _http;
    readonly SshGateway? _ssh;
    volatile SshTunnel? _tunnel;
    readonly CancellationTokenSource _stop = new();
    readonly SemaphoreSlim _send = new(1, 1);
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    readonly Channel<(JsonElement Frame, int Bytes)> _events =
        Channel.CreateBounded<(JsonElement, int)>(new BoundedChannelOptions(4096) { SingleReader = true, SingleWriter = true });
    long _nextId;
    int _backlog;
    int _closed;
    Task? _reader;

    public bool IsOpen => Volatile.Read(ref _closed) == 0 && _socket.State == WebSocketState.Open;
    public void Abort() => _socket.Abort();
    public JsonElement Ready { get; private set; }
    internal bool TranscriptPaging { get; set; }
    internal readonly object MountIdentity = new();
    internal volatile int SubagentReads;
    internal bool NativeSubagents { get; set; }
    internal bool NativeSideQuestions { get; set; }
    internal bool NativeBackground { get; set; }
    internal bool NativeReview { get; set; }
    internal volatile int BackgroundTasks;
    internal Action<GatewayConnection, string>? MountChanging { get; init; }
    internal bool NativeQueue { get; set; }
    internal bool NativeDiscard { get; set; }
    internal bool LegacyDiscard { get; set; }
    internal bool NativeSelection { get; set; }
    internal volatile int SideQuestions;
    internal Action<GatewayConnection, JsonElement>? SideArriving { get; init; }
    internal Action<GatewayConnection>? SideClosed { get; init; }
    internal volatile int ControlReads;
    internal volatile int ControlActions;
    internal Action<JsonElement>? SessionChanging { get; init; }
    internal Action<JsonElement>? SubagentChanging { get; init; }
    internal Action<string>? ControlArriving { get; init; }
    internal Action<string, string, long>? HoldArriving { get; init; }

    internal GatewayConnection(SshGateway? ssh = null)
    {
        _ssh = ssh;
        _http = new HttpMessageInvoker(_handler);
    }

    internal static bool ValidTicket(string? ticket) =>
        ticket is { Length: > 0 and <= 8192 } && ticket.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    public async Task ConnectAsync(Uri endpoint, string ticket, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? proxyHeaders = null)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("ws" or "wss") || !string.IsNullOrEmpty(endpoint.UserInfo) ||
            endpoint.Query.Length > 0 || endpoint.Fragment.Length > 0 || (endpoint.Scheme == "ws" && !endpoint.IsLoopback))
            throw new ArgumentException("Use a wss:// gateway address, or ws:// on loopback, without credentials or query parameters.", nameof(endpoint));
        if (!ValidTicket(ticket))
            throw new ArgumentException("Provide a fresh one-use gateway ticket.", nameof(ticket));

        if (proxyHeaders != null)
            foreach (var (name, value) in proxyHeaders)
                _socket.Options.SetRequestHeader(name, value);
        _socket.Options.AddSubProtocol(Protocol);
        _socket.Options.AddSubProtocol(TicketPrefix + ticket);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        using var forwardStop = _ssh == null ? default : deadline.Token.Register(() => _tunnel?.Dispose());
        if (_ssh != null)
        {
            // A private stdio tunnel avoids a local listening port. Never retry this upgrade
            // on a second transport with the same single-use ticket.
            int opened = 0;
            _handler.ConnectCallback = (request, token) =>
            {
                token.ThrowIfCancellationRequested();
                // SocketsHttpHandler can retain the brackets around the IPv6 loopback literal.
                if (Interlocked.Exchange(ref opened, 1) != 0 || request.DnsEndPoint.Port != endpoint.Port ||
                    (request.DnsEndPoint.Host != endpoint.IdnHost && request.DnsEndPoint.Host != endpoint.Host))
                    throw new IOException("Unexpected SSH gateway connection attempt.");
                var tunnel = new SshTunnel(_ssh, endpoint);
                _tunnel = tunnel;
                deadline.Token.ThrowIfCancellationRequested();
                return ValueTask.FromResult<Stream>(tunnel);
            };
        }
        try
        {
            await _socket.ConnectAsync(endpoint, _http, deadline.Token).ConfigureAwait(false);
            if (_socket.SubProtocol != Protocol)
                throw new InvalidDataException("The gateway did not negotiate the Hermes protocol.");
            var (frame, _) = await ReceiveAsync(deadline.Token).ConfigureAwait(false);
            var parameters = frame.Get("params");
            Ready = parameters.Get("payload");
            if (frame.String("method") != "event" || parameters.String("type") != "gateway.ready" || !Ready.Flag("session_authority"))
                throw new InvalidDataException("The server does not advertise Hermes session authority.");
            _reader = ReadLoopAsync();
        }
        catch (Exception error) when (_ssh != null && deadline.IsCancellationRequested &&
            error is IOException or WebSocketException or ObjectDisposedException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("Timed out connecting to the Hermes gateway over SSH.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out connecting to the Hermes gateway.");
        }
        catch (WebSocketException)
        {
            // The negotiated subprotocol may contain the ticket. Do not copy upgrade diagnostics.
            throw new IOException("The Hermes WebSocket upgrade failed. Check the address and request a fresh ticket.");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The gateway returned an invalid welcome message.");
        }
    }

    async Task<(JsonElement Frame, int Bytes)> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer.GetMemory(4096), cancellationToken).ConfigureAwait(false);
            if (result.MessageType != WebSocketMessageType.Text)
                throw new IOException("The gateway closed the connection or sent a non-text frame.");
            if (buffer.WrittenCount + result.Count > FrameLimit)
                throw new InvalidDataException("Gateway frame exceeds the 8 MiB limit.");
            buffer.Advance(result.Count);
            if (!result.EndOfMessage)
                continue;
            var frame = JsonSerializer.Deserialize<JsonElement>(buffer.WrittenSpan);
            if (frame.ValueKind != JsonValueKind.Object || frame.String("jsonrpc") != "2.0")
                throw new InvalidDataException("Invalid gateway JSON-RPC envelope.");
            return (frame, buffer.WrittenCount);
        }
    }

    async Task ReadLoopAsync()
    {
        Exception failure = Disconnected();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var (frame, bytes) = await ReceiveAsync(_stop.Token).ConfigureAwait(false);
                if (frame.String("method") is { } method)
                {
                    // A control update can already be on the wire while the projection worker
                    // is still delivering an earlier event. Fence pending writes immediately.
                    var parameters = frame.Get("params");
                    if (method == "event" && parameters.Get("type") is { ValueKind: JsonValueKind.String } kind)
                    {
                        if (kind.ValueEquals("btw.complete") || kind.ValueEquals("background.complete"))
                        {
                            SideArriving?.Invoke(this, parameters);
                            // Native replies are private and unsequenced. Main's events still
                            // occupy a parent stream slot even for viewers who did not ask.
                            if (parameters.Long("seq") == null || NativeBackground && kind.ValueEquals("background.complete"))
                                continue;
                        }
                        if (kind.ValueEquals("session.updated") || kind.ValueEquals("session.info") ||
                            kind.ValueEquals("message.start") || kind.ValueEquals("message.complete"))
                        {
                            SessionChanging?.Invoke(parameters);
                            SubagentChanging?.Invoke(parameters);
                        }
                        else if (kind.ValueEquals("subagent.start") || kind.ValueEquals("subagent.spawn_requested") ||
                                 kind.ValueEquals("subagent.complete"))
                            SubagentChanging?.Invoke(parameters);
                        if (kind.ValueEquals("session.control.update") && parameters.String("session_id") is { } id)
                            ControlArriving?.Invoke(id);
                        // New input lifts an upstream queue hold. Block continuations as soon as a
                        // hold arrives, but only allow a release after ordered event projection.
                        else if (kind.ValueEquals("session.info") && parameters.Get("payload").Flag("queue_held") &&
                            parameters.String("session_id") is { } session && parameters.String("replay_epoch") is { } epoch &&
                            parameters.Long("seq") is { } sequence)
                            HoldArriving?.Invoke(session, epoch, sequence);
                    }
                    if (Interlocked.Add(ref _backlog, bytes) > BacklogLimit || !_events.Writer.TryWrite((frame, bytes)))
                        throw new IOException("Gateway event queue is full. Reconnect to restore the session.");
                }
                else if (frame.Long("id") is { } id && _pending.TryRemove(id, out var call))
                {
                    if (frame.EnumerateObject().DistinctBy(field => field.Name).Count() != frame.EnumerateObject().Count() ||
                        frame.TryGetProperty("error", out _) && frame.TryGetProperty("result", out _))
                        call.TrySetException(new InvalidDataException("Ambiguous gateway RPC reply."));
                    else if (frame.TryGetProperty("error", out var error))
                        call.TrySetException(new GatewayRpcException(error));
                    else if (frame.TryGetProperty("result", out var result))
                        call.TrySetResult(result);
                    else
                        call.TrySetException(new InvalidDataException("Missing gateway RPC result."));
                }
            }
        }
        catch (Exception problem) when (problem is WebSocketException or OperationCanceledException or IOException or
                                        JsonException or InvalidDataException or InvalidOperationException)
        {
            if (problem is InvalidDataException)
                failure = problem;
        }
        finally
        {
            Interlocked.Exchange(ref _closed, 1);
            SideClosed?.Invoke(this);
            _tunnel?.Dispose();
            foreach (var call in _pending.Values)
                call.TrySetException(failure);
            _events.Writer.TryComplete(failure);
        }
    }

    public async IAsyncEnumerable<JsonElement> EventsAsync()
    {
        await foreach (var (frame, bytes) in _events.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            Interlocked.Add(ref _backlog, -bytes);
            yield return frame;
        }
    }

    public async Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken cancellationToken,
        Action? beforeSend = null, TimeSpan? responseTimeout = null, bool snapshotPoll = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        if ((method == "session.detach" || method == "session.resume" && !snapshotPoll) && MountChanging is { } changing)
        {
            // A remount can be on the wire while its response and replacement snapshot are
            // still pending. Invalidate previous background consent at the transport boundary.
            var args = JsonSerializer.SerializeToElement(parameters, Wire);
            parameters = args;
            if (args.String("session_id") is { } session)
            {
                var previous = beforeSend;
                beforeSend = () => { previous?.Invoke(); changing(this, session); };
            }
        }
        var id = Interlocked.Increment(ref _nextId);
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = answer;
        try
        {
            await SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } }, cancellationToken, beforeSend)
                .ConfigureAwait(false);
            var timeout = responseTimeout ?? (method == "session.mutate" ? TimeSpan.FromMinutes(11) : TimeSpan.FromSeconds(30));
            return await answer.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("The Hermes gateway did not answer in time. Resume the chat to check the outcome before sending again.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public Task ReplyAsync(string id, object result, CancellationToken cancellationToken, Action? beforeSend = null) =>
        SendAsync(new { jsonrpc = "2.0", id, result }, cancellationToken, beforeSend);

    public Task DeclineAsync(JsonElement id) =>
        SendAsync(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "unknown_method" } }, _stop.Token);

    async Task SendAsync(object frame, CancellationToken cancellationToken, Action? beforeSend = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, Wire);
        if (bytes.Length > FrameLimit)
            throw new ArgumentException("Request exceeds the 8 MiB gateway frame limit.");
        await _send.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsOpen)
                throw new IOException("The gateway is disconnected. Nothing was sent.");
            beforeSend?.Invoke();
            // Cancelling a caller's response wait must not tear down other in-flight requests.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await _socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception problem) when (problem is WebSocketException or ObjectDisposedException ||
                                        problem is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw Disconnected();
        }
        finally
        {
            _send.Release();
        }
    }

    static IOException Disconnected() =>
        new("Gateway disconnected. Resume the chat to check the outcome before sending again.");

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0 && _reader != null && _socket.State == WebSocketState.Open)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await _send.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    if (_socket.State == WebSocketState.Open)
                        await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token).ConfigureAwait(false);
                }
                finally { _send.Release(); }
                await _reader.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception problem) when (problem is WebSocketException or OperationCanceledException or IOException)
            {
                // A failed close handshake is followed by local teardown.
            }
        }
        _stop.Cancel();
        _socket.Abort();
        if (_tunnel is { } tunnel) await tunnel.DisposeAsync().ConfigureAwait(false);
        if (_reader is not null)
            await _reader.ConfigureAwait(false);
        _socket.Dispose();
        _http.Dispose();
        _stop.Dispose();
    }
}
