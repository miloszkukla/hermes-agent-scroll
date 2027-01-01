using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;

namespace Hermes.Messaging;

internal sealed class SlackAdapter(AdapterSettings settings, HttpClient client) : PlatformAdapter(settings, client, 39_000)
{
    private string _team = "";
    private string _user = "";

    private async Task<JsonElement> CallAsync(string method, string token, object body, CancellationToken cancellationToken)
    {
        var result = await RequestAsync($"https://slack.com/api/{method}", body, cancellationToken,
            new AuthenticationHeaderValue("Bearer", token), delivery: method == "chat.postMessage").ConfigureAwait(false);
        if (result.True("ok"))
            return result;
        if (result.Text("error") is "invalid_auth" or "not_authed" or "token_revoked" or "account_inactive"
            or "missing_scope" or "not_allowed_token_type" or "token_expired")
            throw new ConfigurationFailure();
        throw new HttpRequestException("Slack request failed.");
    }

    internal override async Task IdentifyAsync(CancellationToken token)
    {
        var identity = await CallAsync("auth.test", Settings.Token, new { }, token).ConfigureAwait(false);
        _team = identity.Text("team_id") ?? throw new ConfigurationFailure();
        _user = identity.Text("user_id") ?? throw new ConfigurationFailure();
        BotId = _team + "/" + _user;
    }

    internal override async Task ListenAsync(Action<IncomingMessage> offer, CancellationToken token)
    {
        var result = await CallAsync("apps.connections.open", Settings.AppToken!, new { }, token).ConfigureAwait(false);
        using var socket = await OpenSocketAsync(SocketUrl(result.Text("url"), "slack.com"), token).ConfigureAwait(false);
        ListenerReady?.Invoke();
        await ReceiveEventsAsync(socket, offer, token).ConfigureAwait(false);
    }

    internal async Task ReceiveEventsAsync(WebSocket socket, Action<IncomingMessage> offer, CancellationToken token)
    {
        while (true)
        {
            var envelope = await ReceiveAsync(socket, token).ConfigureAwait(false);
            if (envelope.Text("type") == "disconnect")
                return;
            if (envelope.Text("envelope_id") is not { Length: > 0 } id)
                continue;
            if (envelope.Text("type") == "events_api" && Parse(envelope.Field("payload")) is { } message)
                offer(message);
            // Ack after durable admission, independently of slow model calls.
            await SendFrameAsync(socket, new { envelope_id = id }, token).ConfigureAwait(false);
        }
    }

    internal IncomingMessage? Parse(JsonElement payload)
    {
        var e = payload.Field("event");
        if (payload.Text("team_id") != _team ||
            e.Text("team") is { } team && team != _team ||
            e.Text("user_team") is { } origin && origin != _team ||
            e.Text("type") is not ("message" or "app_mention") ||
            e.Text("subtype") != null || e.Text("bot_id") != null || e.Text("app_id") != null ||
            e.Field("bot_profile").ValueKind == JsonValueKind.Object ||
            e.Text("user") is not { Length: > 0 } author || author == _user ||
            e.Text("channel") is not { Length: > 0 } channel ||
            e.Text("ts") is not { Length: > 0 } ts || e.Text("text") is not { Length: > 0 } content)
            return null;
        bool direct = e.Text("channel_type") == "im" && channel.StartsWith('D');
        string handle = $"<@{_user}>";
        bool mentioned = content.Contains(handle, StringComparison.Ordinal);
        string? thread = e.Text("thread_ts") ?? (direct ? null : ts);
        string text = content.Replace(handle, " ", StringComparison.Ordinal).Trim();
        return new("slack", BotId, author, channel, thread, ts, text, direct, mentioned);
    }

    protected override Task SendChunkAsync(IncomingMessage message, string text, bool first, CancellationToken token) =>
        CallAsync("chat.postMessage", Settings.Token, new
        {
            channel = message.ChatId,
            thread_ts = message.ThreadId,
            text,
            mrkdwn = false,
            parse = "none",
            link_names = false,
            unfurl_links = false,
            unfurl_media = false
        }, token);
}
