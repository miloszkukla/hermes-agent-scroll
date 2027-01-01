using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;

namespace Hermes.Messaging;

internal sealed class DiscordAdapter(AdapterSettings settings, HttpClient client) : PlatformAdapter(settings, client, 2000)
{
    private const string Api = "https://discord.com/api/v10/";
    private string? _session;
    private Uri? _resume;
    private long? _sequence;
    private AuthenticationHeaderValue Authorization => new("Bot", Settings.Token);

    internal override async Task IdentifyAsync(CancellationToken token)
    {
        var user = await RequestAsync(Api + "users/@me", null, token, Authorization).ConfigureAwait(false);
        if (!user.True("bot") || user.Text("id") is not { Length: > 0 } id)
            throw new ConfigurationFailure();
        BotId = id;
    }

    internal override async Task ListenAsync(Action<IncomingMessage> offer, CancellationToken token)
    {
        var endpoint = _resume;
        if (endpoint == null)
        {
            var gateway = await RequestAsync(Api + "gateway/bot", null, token, Authorization).ConfigureAwait(false);
            endpoint = SocketUrl(gateway.Text("url"), "discord.gg");
        }
        var uri = new UriBuilder(endpoint) { Query = "v=10&encoding=json" }.Uri;
        using var socket = await OpenSocketAsync(uri, token).ConfigureAwait(false);
        try { await ReceiveEventsAsync(socket, offer, token).ConfigureAwait(false); }
        catch (SocketClosed ex) when (ex.Code is 4004 or >= 4010 and <= 4014)
        {
            throw new ConfigurationFailure();
        }
        catch (SocketClosed ex) when (ex.Code is 4007 or 4009)
        {
            ForgetSession();
        }
    }

    internal async Task ReceiveEventsAsync(WebSocket socket, Action<IncomingMessage> offer, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var hello = await ReceiveAsync(socket, timeout.Token).ConfigureAwait(false);
        if (hello.Number("op") != 10 || hello.Field("d").Number("heartbeat_interval") is not long period ||
            period is < 1000 or > 300_000)
            throw new IOException("Missing Discord greeting.");

        if (_session != null && _sequence.HasValue)
        {
            await SendFrameAsync(socket, new
            {
                op = 6, d = new { token = Settings.Token, session_id = _session, seq = _sequence }
            }, token).ConfigureAwait(false);
        }
        else
        {
            await SendFrameAsync(socket, new
            {
                op = 2,
                d = new
                {
                    token = Settings.Token,
                    intents = (1 << 9) | (1 << 12), // Guild and direct messages. No privileged content intent.
                    properties = new { os = Environment.OSVersion.Platform.ToString(), browser = "Hermes", device = "Hermes" }
                }
            }, token).ConfigureAwait(false);
        }

        bool waiting = false;
        using var listen = CancellationTokenSource.CreateLinkedTokenSource(token);
        var beat = Task.Delay(TimeSpan.FromMilliseconds(period * Random.Shared.NextDouble()), listen.Token);
        Task<JsonElement>? pending = null;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                pending ??= ReceiveAsync(socket, listen.Token);
                if (await Task.WhenAny(beat, pending).ConfigureAwait(false) == beat)
                {
                    if (waiting)
                        throw new IOException("Discord heartbeat lost.");
                    await SendFrameAsync(socket, new { op = 1, d = _sequence }, token).ConfigureAwait(false);
                    waiting = true;
                    beat = Task.Delay(TimeSpan.FromMilliseconds(period), listen.Token);
                    continue;
                }

                var frame = await pending.ConfigureAwait(false);
                pending = null;
                var data = frame.Field("d");
                switch (frame.Number("op"))
                {
                    case 0:
                        if (frame.Text("t") == "READY")
                        {
                            if (data.Field("user").Text("id") != BotId)
                                throw new ConfigurationFailure();
                            _session = data.Text("session_id");
                            _resume = SocketUrl(data.Text("resume_gateway_url"), "discord.gg");
                            ListenerReady?.Invoke();
                        }
                        else if (frame.Text("t") == "RESUMED")
                            ListenerReady?.Invoke();
                        else if (frame.Text("t") == "MESSAGE_CREATE" && Parse(data) is { } message)
                            offer(message);
                        _sequence = frame.Number("s") ?? _sequence;
                        break;
                    case 1:
                        await SendFrameAsync(socket, new { op = 1, d = _sequence }, token).ConfigureAwait(false);
                        break;
                    case 7:
                        return;
                    case 9:
                        if (data.ValueKind != JsonValueKind.True)
                            ForgetSession();
                        return;
                    case 11:
                        waiting = false;
                        break;
                }
            }
        }
        finally
        {
            await listen.CancelAsync().ConfigureAwait(false);
            if (pending != null)
                await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private void ForgetSession()
    {
        _session = null;
        _sequence = null;
        _resume = null;
    }

    internal IncomingMessage? Parse(JsonElement e)
    {
        var author = e.Field("author");
        if (author.True("bot") || author.True("system") || e.Text("webhook_id") != null ||
            e.Number("type") is not (null or 0 or 19) ||
            author.Text("id") is not { Length: > 0 } sender || sender == BotId ||
            e.Text("channel_id") is not { Length: > 0 } channel || !channel.All(char.IsAsciiDigit) ||
            e.Text("id") is not { Length: > 0 } eventId ||
            e.Text("content") is not { Length: > 0 } content)
            return null;

        string mention = $"<@{BotId}>";
        string nickname = $"<@!{BotId}>";
        bool direct = e.Text("guild_id") == null;
        bool mentioned = content.Contains(mention, StringComparison.Ordinal) || content.Contains(nickname, StringComparison.Ordinal);
        string text = content.Replace(mention, " ", StringComparison.Ordinal).Replace(nickname, " ", StringComparison.Ordinal).Trim();
        // Discord threads have their own channel ID and therefore a separate conversation scope.
        return new("discord", BotId, sender, channel, null, eventId, text, direct, mentioned);
    }

    protected override Task SendChunkAsync(IncomingMessage message, string text, bool first, CancellationToken token) =>
        RequestAsync(Api + $"channels/{message.ChatId}/messages", new
        {
            content = text,
            flags = 4, // SUPPRESS_EMBEDS
            allowed_mentions = new { parse = Array.Empty<string>(), replied_user = false },
            message_reference = Settings.Report != null ? null : new { message_id = message.EventId, fail_if_not_exists = false }
        }, token, Authorization, delivery: true);
}
