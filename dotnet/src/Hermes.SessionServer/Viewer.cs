using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Hermes.Application;
using Hermes.Core;

namespace Hermes.SessionServer;

/// <summary>One read loop and one send loop per socket. Slow viewers can recover via replay.</summary>
internal sealed class Viewer(SessionAuthority owner, WebSocket socket)
{
    readonly Channel<byte[]> _out = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4096) { SingleReader = true });
    readonly Dictionary<string, (string SessionId, ChatAttachment Attachment, bool Paused)> _staged = [];
    int _backlog;
    internal bool ContextBudget { get; set; }

    internal async Task RunAsync(CancellationToken disconnect, CancellationToken stopping)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(disconnect, stopping);
        var writer = WriteAsync(lifetime.Token);
        try
        {
            Send(owner.Ready);
            owner.Register(this);
            while (socket.State == WebSocketState.Open && !lifetime.IsCancellationRequested)
            {
                var message = await ReadAsync(lifetime.Token);
                if (message == null) break;
                await HandleAsync(message.Value, lifetime.Token);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Viewer lifetime and turn lifetime are independent.
        }
        finally
        {
            owner.Detach(this);
            _staged.Clear();
            _out.Writer.TryComplete();
            lifetime.CancelAfter(TimeSpan.FromSeconds(1));
            await writer;
            if (socket.State == WebSocketState.CloseReceived)
            {
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", lifetime.Token); }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
            }
        }
    }

    async Task<JsonElement?> ReadAsync(CancellationToken token)
    {
        var buffer = new ArrayBufferWriter<byte>();
        while (true)
        {
            var chunk = await socket.ReceiveAsync(buffer.GetMemory(8192), token);
            if (chunk.MessageType == WebSocketMessageType.Close) return null;
            if (chunk.MessageType != WebSocketMessageType.Text || buffer.WrittenCount + chunk.Count > Wire.FrameLimit)
                throw new IOException("Invalid gateway frame.");
            buffer.Advance(chunk.Count);
            if (chunk.EndOfMessage) break;
        }
        try
        {
            return JsonSerializer.Deserialize<JsonElement>(buffer.WrittenSpan, Wire.Json);
        }
        catch (JsonException)
        {
            Error(null, -32700, "parse_error");
            return default(JsonElement);
        }
    }

    async Task HandleAsync(JsonElement frame, CancellationToken token)
    {
        if (frame.ValueKind == JsonValueKind.Undefined) return;
        var id = frame.Get("id");
        if (id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) || id.GetRawText().Length > 256)
        {
            Error(null, -32600, "invalid_request");
            return;
        }
        try
        {
            if (frame.Text("jsonrpc") != "2.0" || frame.Text("method") is not { Length: > 0 } method)
                throw new RpcFault("invalid_request", -32600);
            var parameters = frame.Get("params");
            if (parameters.ValueKind == JsonValueKind.Undefined) parameters = JsonSerializer.SerializeToElement(new { });
            if (parameters.ValueKind != JsonValueKind.Object) throw new RpcFault("invalid_params");
            object result = method switch
            {
                "image.attach_bytes" => await StageAsync(parameters, token),
                "session.context_breakdown" => owner.ContextBreakdown(this, parameters, token),
                "session.transcript" => owner.Transcript(this, parameters, token),
                _ => owner.Dispatch(this, method, parameters)
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, result });
            if (bytes.Length > Wire.FrameLimit) Error(id, -32001, "result_too_large");
            else Enqueue(bytes);
        }
        catch (RpcFault error) { Error(id, error.Code, error.Message); }
        catch (KeyNotFoundException) { Error(id, -32004, "not_found"); }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidDataException)
        {
            Error(id, -32602, "invalid_params");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { Error(id, -32603, "internal_error"); }
    }

    async Task<object> StageAsync(JsonElement p, CancellationToken token)
    {
        p.Allow("session_id", "filename", "content_base64");
        var session = p.Require("session_id");
        owner.RequireMounted(this, session);
        // A paused request may reuse its original handles. A client which uploads
        // the files again must also be able to retry a full batch on this socket.
        string? replace = null;
        if (_staged.Count >= Attachments.Limit)
            replace = _staged.FirstOrDefault(e => e.Value.Paused && e.Value.SessionId == session).Key
                ?? throw new RpcFault("too_many_attachments");
        var name = p.Require("filename");
        if (name.Contains('/') || name.Contains('\\')) throw new RpcFault("invalid_filename");
        var bytes = Convert.FromBase64String(p.Require("content_base64", Wire.FrameLimit));
        using var stream = new MemoryStream(bytes, writable: false);
        var image = await Attachments.ReadAsync(name, stream, token);
        if (!image.MediaType.StartsWith("image/", StringComparison.Ordinal)) throw new RpcFault("invalid_image");
        var path = "upload:" + Wire.Id();
        if (replace != null) _staged.Remove(replace);
        _staged.Add(path, (session, image, false));
        return new { path, mime = image.MediaType, filename = image.Name, size = bytes.Length };
    }

    internal ChatAttachment[] Images(string sessionId, JsonElement attachments)
    {
        if (attachments.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return [];
        if (attachments.ValueKind != JsonValueKind.Array || attachments.GetArrayLength() > Attachments.Limit)
            throw new RpcFault("invalid_attachments");
        return attachments.EnumerateArray().Select(reference =>
        {
            var path = reference.Require("path");
            if (!_staged.TryGetValue(path, out var item) || item.SessionId != sessionId ||
                item.Attachment.MediaType != reference.Require("mime"))
                throw new RpcFault("invalid_attachment");
            return item.Attachment;
        }).ToArray();
    }

    internal void PauseImages(JsonElement attachments)
    {
        if (attachments.ValueKind != JsonValueKind.Array) return;
        foreach (var reference in attachments.EnumerateArray())
        {
            var path = reference.Require("path");
            var item = _staged[path];
            _staged[path] = (item.SessionId, item.Attachment, true);
        }
    }

    internal void ReleaseImages(JsonElement attachments)
    {
        if (attachments.ValueKind == JsonValueKind.Array)
            foreach (var item in attachments.EnumerateArray()) _staged.Remove(item.Require("path"));
    }

    void Error(JsonElement? id, int code, string message) =>
        Send(new { jsonrpc = "2.0", id, error = new { code, message } });

    internal void Send(object message) => Enqueue(JsonSerializer.SerializeToUtf8Bytes(message));

    internal void Enqueue(byte[] bytes)
    {
        if (bytes.Length > Wire.FrameLimit || Interlocked.Add(ref _backlog, bytes.Length) > 16 * 1024 * 1024 ||
            !_out.Writer.TryWrite(bytes))
            socket.Abort();
    }

    async Task WriteAsync(CancellationToken token)
    {
        try
        {
            await foreach (var bytes in _out.Reader.ReadAllAsync(token))
            {
                Interlocked.Add(ref _backlog, -bytes.Length);
                await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
        {
            socket.Abort();
        }
    }
}
