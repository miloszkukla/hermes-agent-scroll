using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;

namespace Hermes.Messaging;

internal sealed class MattermostAdapter(AdapterSettings settings, HttpClient client) : PlatformAdapter(settings, client, 4_000)
{
    private string _account = "";
    private string _handle = "";
    private string Api => new Uri(Settings.Server!, "api/v4/").AbsoluteUri;
    private AuthenticationHeaderValue Authorization => new("Bearer", Settings.Token);
    internal Uri SocketEndpoint => new UriBuilder(Api + "websocket") { Scheme = "wss" }.Uri;

    internal override async Task IdentifyAsync(CancellationToken token)
    {
        var user = await RequestAsync(Api + "users/me", null, token, Authorization).ConfigureAwait(false);
        if (user.Text("id") is not { Length: > 0 } id || user.Text("username") is not { Length: > 0 } username)
            throw new ConfigurationFailure();
        _account = id;
        _handle = "@" + username;
        BotId = Settings.Server!.AbsoluteUri + id;
    }

    internal override async Task ListenAsync(Action<IncomingMessage> offer, CancellationToken token)
    {
        using var socket = await OpenSocketAsync(SocketEndpoint, token).ConfigureAwait(false);
        await ReceiveEventsAsync(socket, offer, token).ConfigureAwait(false);
    }

    internal async Task ReceiveEventsAsync(WebSocket socket, Action<IncomingMessage> offer, CancellationToken token)
    {
        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            handshake.CancelAfter(TimeSpan.FromSeconds(20));
            await SendFrameAsync(socket, new
            {
                seq = 1, action = "authentication_challenge", data = new { token = Settings.Token }
            }, handshake.Token).ConfigureAwait(false);
            while (true)
            {
                var response = await ReceiveAsync(socket, handshake.Token).ConfigureAwait(false);
                if (response.Number("seq_reply") != 1)
                    continue;
                if (response.Text("status") != "OK")
                    throw new ConfigurationFailure();
                ListenerReady?.Invoke();
                break;
            }
        }

        while (true)
        {
            var frame = await ReceiveAsync(socket, token).ConfigureAwait(false);
            if (Parse(frame) is not { } input || !Settings.Permits(input, BotId))
                continue;
            // Trust the server's account record, not sender-provided post props.
            var author = await RequestAsync(Api + "users/" + Uri.EscapeDataString(input.SenderId),
                null, token, Authorization).ConfigureAwait(false);
            if (author.Text("id") == input.SenderId &&
                author.Field("is_bot").ValueKind is JsonValueKind.False or JsonValueKind.Undefined &&
                author.Number("delete_at") is null or 0)
                offer(input);
        }
    }

    internal IncomingMessage? Parse(JsonElement frame)
    {
        var data = frame.Field("data");
        if (frame.Text("event") != "posted" || data.Text("post") is not { Length: > 0 } json ||
            data.Text("channel_type") is not ("D" or "O" or "P" or "G"))
            return null;
        JsonElement post;
        try { post = JsonElement.Parse(json); }
        catch (JsonException) { return null; }

        var props = post.Field("props");
        if (post.Text("user_id") is not { Length: > 0 } author || author == _account ||
            post.Text("id") is not { Length: > 0 } id || post.Text("channel_id") is not { Length: > 0 } channel ||
            post.Text("message") is not { Length: > 0 } text ||
            post.Text("type") is not (null or "" or "slack_attachment") ||
            props.True("from_webhook") || string.Equals(props.Text("from_webhook"), "true", StringComparison.OrdinalIgnoreCase) ||
            props.True("from_bot") || string.Equals(props.Text("from_bot"), "true", StringComparison.OrdinalIgnoreCase))
            return null;
        bool direct = data.Text("channel_type") == "D";
        text = text.Trim();
        bool mentioned = text.StartsWith(_handle, StringComparison.OrdinalIgnoreCase) && text.Length > _handle.Length &&
            (char.IsWhiteSpace(text[_handle.Length]) || text[_handle.Length] is ':' or ',');
        if (mentioned)
            text = text[_handle.Length..].TrimStart(':', ',', ' ', '\r', '\n', '\t');
        string? thread = post.Text("root_id");
        if (string.IsNullOrEmpty(thread))
            thread = Settings.StartThreads && !direct ? id : null;
        return new("mattermost", BotId, author, channel, thread, id, text, direct, mentioned);
    }

    protected override Task SendChunkAsync(IncomingMessage message, string text, bool first, CancellationToken token) =>
        RequestAsync(Api + "posts", new
        {
            channel_id = message.ChatId,
            root_id = message.ThreadId,
            message = text,
            props = new { disable_mentions = true }
        }, token, Authorization, delivery: true);
}
