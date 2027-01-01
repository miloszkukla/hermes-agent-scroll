using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hermes.Messaging;

internal sealed class ConfigurationFailure : Exception;
internal sealed class PlatformFailure(HttpStatusCode status, string? errorCode)
    : HttpRequestException("Platform request was rejected.", null, status)
{
    internal string? ErrorCode { get; } = errorCode;
}

internal sealed class SocketClosed(int code) : IOException
{
    internal int Code { get; } = code;
}

internal abstract class PlatformAdapter(AdapterSettings settings, HttpClient client, int limit)
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    internal AdapterSettings Settings => settings;
    protected HttpClient Client => client;
    internal string BotId { get; private protected set; } = "";
    internal Action? ListenerReady { get; set; }

    internal abstract Task IdentifyAsync(CancellationToken token);
    internal abstract Task ListenAsync(Action<IncomingMessage> offer, CancellationToken token);
    protected abstract Task SendChunkAsync(IncomingMessage message, string text, bool first, CancellationToken token);

    internal async Task SendAsync(IncomingMessage message, string reply, CancellationToken token)
    {
        bool first = true;
        foreach (string chunk in Chunks(reply, limit))
        {
            if (!first)
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await SendChunkAsync(message, chunk, first, token).ConfigureAwait(false);
            first = false;
        }
    }

    internal static IEnumerable<string> Chunks(string text, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 2);
        int start = 0;
        while (text.Length - start > limit)
        {
            int end = start + limit;
            int split = text.LastIndexOf('\n', end - 1, limit);
            if (split < start + limit / 2)
                split = text.LastIndexOf(' ', end - 1, limit);
            if (split >= start + limit / 2)
                end = split + 1;
            if (char.IsHighSurrogate(text[end - 1]))
                end--;
            yield return text[start..end];
            start = end;
        }
        if (start < text.Length)
            yield return text[start..];
    }

    internal static bool IsTransportError(Exception ex) =>
        ex is HttpRequestException or WebSocketException or IOException or JsonException or OperationCanceledException;

    protected async Task<JsonElement> RequestAsync(string url, object? body, CancellationToken token,
        AuthenticationHeaderValue? authorization = null, HttpMethod? method = null,
        Action<HttpRequestHeaders>? configureHeaders = null, bool delivery = false, Func<bool>? admitOnce = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method ?? (body == null ? HttpMethod.Get : HttpMethod.Post), url);
            request.Headers.Authorization = authorization;
            configureHeaders?.Invoke(request.Headers);
            if (body != null)
                request.Content = JsonContent.Create(body, options: Json);
            var report = delivery ? Settings.Report : null;
            report?.BeforeWrite(token);
            if (admitOnce?.Invoke() == false) throw new ConfigurationFailure();
            using var response = await client.SendAsync(request, token).ConfigureAwait(false);
            if ((int)response.StatusCode is 400 or 401 or 403 or 404 or 405 or 413 or 415 or 422 or 429)
                report?.Rejected();
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Conflict)
                throw new ConfigurationFailure();
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt == 0 && admitOnce == null && !Settings.IsBridge && Settings.Report == null)
            {
                double? delay = response.Headers.RetryAfter?.Delta?.TotalSeconds;
                if (delay == null)
                {
                    var error = JsonElement.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
                    var retry = error.Field("retry_after");
                    if (retry.ValueKind == JsonValueKind.Undefined)
                        retry = error.Field("parameters").Field("retry_after");
                    if (retry.ValueKind == JsonValueKind.Number && retry.TryGetDouble(out double seconds))
                        delay = seconds;
                    if (error.Number("retry_after_ms") is long milliseconds)
                        delay = milliseconds / 1000d;
                }
                if (delay > 120)
                    throw new HttpRequestException("Rate limited.");
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(0.1, delay ?? 1)), token).ConfigureAwait(false);
                continue;
            }
            var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string? code = null;
                try { code = JsonElement.Parse(bytes).Text("errcode"); }
                catch (JsonException) { }
                throw new PlatformFailure(response.StatusCode, code);
            }
            var result = JsonElement.Parse(bytes);
            report?.Confirm(result);
            return result;
        }
    }

    protected async Task<ClientWebSocket> OpenSocketAsync(Uri uri, CancellationToken token)
    {
        var socket = new ClientWebSocket();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
            // Use the host's transport so socket upgrades cannot follow redirects.
            await socket.ConnectAsync(uri, client, timeout.Token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static Uri SocketUrl(string? address, string suffix)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != "wss" || !url.IsDefaultPort
            || url.UserInfo.Length != 0 || !url.IdnHost.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))
            throw new ConfigurationFailure();
        return url;
    }

    protected static async Task<JsonElement> ReceiveAsync(WebSocket socket, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        while (true)
        {
            var frame = await socket.ReceiveAsync(chunk.AsMemory(), token).ConfigureAwait(false);
            if (frame.MessageType == WebSocketMessageType.Close)
                throw new SocketClosed((int?)socket.CloseStatus ?? 0);
            if (frame.MessageType != WebSocketMessageType.Text || buffer.Length + frame.Count > 4 * 1024 * 1024)
                throw new IOException("Unexpected platform frame.");
            buffer.Write(chunk, 0, frame.Count);
            if (frame.EndOfMessage)
                return JsonElement.Parse(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        }
    }

    protected static Task SendFrameAsync(WebSocket socket, object frame, CancellationToken token) =>
        socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(frame)), WebSocketMessageType.Text, true, token);
}

internal static class JsonFields
{
    internal static JsonElement Field(this JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;

    internal static string? Text(this JsonElement item, string name) =>
        item.Field(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    internal static long? Number(this JsonElement item, string name) =>
        item.Field(name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out long n) ? n : null;

    internal static bool True(this JsonElement item, string name) =>
        item.Field(name).ValueKind == JsonValueKind.True;
}
