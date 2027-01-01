using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Hermes.Messaging;

/// <summary>Matrix Client-Server v3 text transport for explicitly joined, unencrypted rooms.</summary>
internal sealed class MatrixAdapter(AdapterSettings settings, HttpClient client, MessageLedger? ledger, Action<string>? log = null)
    : PlatformAdapter(settings, client, 4_800)
{
    private string _user = "";
    private string _cursorKey = "";
    private string _filter = "";
    private string Api => new Uri(Settings.Server!, "_matrix/client/v3/").AbsoluteUri;
    private AuthenticationHeaderValue Authorization => new("Bearer", Settings.Token);

    internal override async Task IdentifyAsync(CancellationToken token)
    {
        var user = await RequestAsync(Api + "account/whoami", null, token, Authorization).ConfigureAwait(false);
        _user = user.Text("user_id") ?? throw new ConfigurationFailure();
        if (!_user.StartsWith('@') || !_user.Contains(':'))
            throw new ConfigurationFailure();
        BotId = Settings.Server!.AbsoluteUri + _user;
        var rooms = Settings.Channels.Order(StringComparer.Ordinal).ToArray();
        _cursorKey = JsonSerializer.Serialize(new { bot = BotId, rooms, users = Settings.Users.Order(StringComparer.Ordinal) });
        _filter = Uri.EscapeDataString(JsonSerializer.Serialize(new
        {
            presence = new { types = Array.Empty<string>() },
            account_data = new { types = Array.Empty<string>() },
            room = new
            {
                rooms,
                state = new { types = new[] { "m.room.encryption" } },
                timeline = new { limit = 100, types = new[] { "m.room.message", "m.room.encryption" } }
            }
        }));
    }

    internal override async Task ListenAsync(Action<IncomingMessage> offer, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            await SyncOnceAsync(offer, token).ConfigureAwait(false);
            ListenerReady?.Invoke();
        }
    }

    internal async Task SyncOnceAsync(Action<IncomingMessage> offer, CancellationToken token)
    {
        if (ledger == null)
            throw new InvalidOperationException("The report sender cannot read room history.");
        string? since = ledger.GetCursor(_cursorKey);
        string query = since == null ? "timeout=0" : "timeout=30000&since=" + Uri.EscapeDataString(since);
        var sync = await RequestAsync(Api + "sync?set_presence=offline&filter=" + _filter + "&" + query,
            null, token, Authorization).ConfigureAwait(false);
        if (sync.Text("next_batch") is not { Length: > 0 } next)
            throw new JsonException();
        var joined = sync.Field("rooms").Field("join");
        // Establish a fresh baseline on first use. Never answer a historical
        // backlog merely because someone enabled the bot for a new set of rooms.
        if (since != null && joined.ValueKind == JsonValueKind.Object)
        {
            foreach (var room in joined.EnumerateObject())
            {
                var timeline = room.Value.Field("timeline");
                var events = timeline.Field("events");
                if (!Settings.Channels.Contains(room.Name) || events.ValueKind != JsonValueKind.Array ||
                    Encrypted(room.Value.Field("state").Field("events")) || Encrypted(events))
                    continue;
                if (timeline.True("limited"))
                    log?.Invoke("Matrix returned a limited timeline. Earlier messages may be missing.");
                bool checkedRoom = false;
                foreach (var e in events.EnumerateArray())
                {
                    if (Parse(room.Name, e) is not { } input || !Settings.Permits(input, BotId))
                        continue;
                    if (!checkedRoom && !await IsPlaintextRoomAsync(room.Name, token).ConfigureAwait(false))
                        break;
                    checkedRoom = true;
                    offer(input);
                }
            }
        }
        // Advance only after every accepted event is durable. Replayed events
        // are deduplicated if the process exits between admission and this write.
        ledger.SetCursor(_cursorKey, next);
    }

    private static bool Encrypted(JsonElement events) => events.ValueKind == JsonValueKind.Array &&
        events.EnumerateArray().Any(e => e.Text("type") == "m.room.encryption");

    private async Task<bool> IsPlaintextRoomAsync(string room, CancellationToken token)
    {
        try
        {
            await RequestAsync(Api + "rooms/" + Uri.EscapeDataString(room) + "/state/m.room.encryption",
                null, token, Authorization).ConfigureAwait(false);
        }
        catch (PlatformFailure ex) when (ex.StatusCode == HttpStatusCode.NotFound && ex.ErrorCode == "M_NOT_FOUND")
        {
            return true;
        }
        catch (ConfigurationFailure)
        {
            // Access to this room's state was denied.
        }
        return false;
    }

    internal IncomingMessage? Parse(string room, JsonElement e)
    {
        var content = e.Field("content");
        var relation = content.Field("m.relates_to");
        if (e.Text("type") != "m.room.message" || content.Text("msgtype") != "m.text" ||
            e.Text("sender") is not { Length: > 0 } sender || sender == _user ||
            e.Text("event_id") is not { Length: > 0 } id || content.Text("body") is not { Length: > 0 } text ||
            relation.Text("rel_type") is not (null or "m.thread"))
            return null;
        string? thread = null;
        if (relation.Text("rel_type") == "m.thread")
        {
            thread = relation.Text("event_id");
            if (string.IsNullOrEmpty(thread))
                return null;
        }
        if (relation.Field("m.in_reply_to").ValueKind == JsonValueKind.Object &&
            text.StartsWith("> ", StringComparison.Ordinal) && text.IndexOf("\n\n", StringComparison.Ordinal) is >= 0 and var split)
            text = text[(split + 2)..];

        var users = content.Field("m.mentions").Field("user_ids");
        bool mentioned = users.ValueKind == JsonValueKind.Array &&
            users.EnumerateArray().Any(u => u.ValueKind == JsonValueKind.String && u.GetString() == _user);
        text = text.Trim();
        if (text.StartsWith(_user, StringComparison.Ordinal) && text.Length > _user.Length &&
            (char.IsWhiteSpace(text[_user.Length]) || text[_user.Length] == ':' &&
                text.Length > _user.Length + 1 && char.IsWhiteSpace(text[_user.Length + 1])))
        {
            text = text[_user.Length..].TrimStart(':', ' ', '\r', '\n', '\t');
            mentioned = true;
        }
        return new("matrix", BotId, sender, room, thread, id, text, false, mentioned);
    }

    protected override async Task SendChunkAsync(IncomingMessage message, string text, bool first, CancellationToken token)
    {
        // A room may have become encrypted while a reply was being generated.
        if (!await IsPlaintextRoomAsync(message.ChatId, token).ConfigureAwait(false))
            throw new ConfigurationFailure();
        var body = new Dictionary<string, object>
        {
            ["msgtype"] = "m.notice",
            ["body"] = text,
            ["m.mentions"] = new { }
        };
        if (message.ThreadId != null)
            body["m.relates_to"] = new { rel_type = "m.thread", event_id = message.ThreadId };
        string url = Api + "rooms/" + Uri.EscapeDataString(message.ChatId) +
            "/send/m.room.message/" + Guid.NewGuid().ToString("N");
        await RequestAsync(url, body, token, Authorization, HttpMethod.Put, delivery: true).ConfigureAwait(false);
    }
}
