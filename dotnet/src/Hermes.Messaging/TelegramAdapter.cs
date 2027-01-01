using System.Globalization;
using System.Text.Json;
using Hermes.Speech;

namespace Hermes.Messaging;

internal sealed partial class TelegramAdapter(AdapterSettings settings, HttpClient client, SpeechClient? speech = null)
    : PlatformAdapter(settings, client, 4096)
{
    private string? _username;

    private async Task<JsonElement> CallAsync(string method, object body, CancellationToken token, Func<bool>? admitOnce = null)
    {
        var response = await RequestAsync($"https://api.telegram.org/bot{Settings.Token}/{method}", body, token,
                delivery: method == "sendMessage", admitOnce: admitOnce)
            .ConfigureAwait(false);
        if (!Unique(response) || !response.True("ok"))
            throw new HttpRequestException("Telegram request failed.");
        return response.Field("result");
    }

    internal override async Task IdentifyAsync(CancellationToken token)
    {
        var bot = await CallAsync("getMe", new { }, token).ConfigureAwait(false);
        if (!Unique(bot) || bot.Number("id") is not > 0 || !bot.True("is_bot"))
            throw new ConfigurationFailure();
        BotId = bot.Number("id")!.Value.ToString(CultureInfo.InvariantCulture);
        _username = bot.Text("username");
        _topicsEnabled = Capability(bot, "has_topics_enabled");
        _userTopics = Capability(bot, "allows_users_to_create_topics");
    }

    internal override async Task ListenAsync(Action<IncomingMessage> offer, CancellationToken token)
    {
        // Telegram confirms delivery when the next poll moves offset past a
        // message. Persist accepted events before moving the cursor.
        long? offset = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var updates = await CallAsync("getUpdates", new
            {
                offset, limit = 50, timeout = 30, allowed_updates = new[] { "message" }
            }, token).ConfigureAwait(false);
            if (updates.ValueKind != JsonValueKind.Array)
                throw new JsonException();
            ListenerReady?.Invoke();
            foreach (var update in updates.EnumerateArray())
            {
                if (update.Number("update_id") is not long id || id < 0 || id == long.MaxValue)
                    continue;
                if (Parse(update) is { } message)
                    offer(message);
                offset = id + 1;
            }
        }
    }

    internal IncomingMessage? Parse(JsonElement update)
    {
        var message = update.Field("message");
        var chat = message.Field("chat");
        var author = message.Field("from");
        string? text = message.Text("text");
        if (!Unique(update) || !Unique(message) || !Unique(chat) || !Unique(author) ||
            author.Field("is_bot").ValueKind != JsonValueKind.False ||
            author.Number("id") is not long sender || sender <= 0 ||
            message.Number("message_id") is not long messageId || messageId <= 0 ||
            chat.Number("id") is not long peer || chat.Text("type") is not ("private" or "group" or "supergroup") ||
            message.Field("sender_chat").ValueKind == JsonValueKind.Object ||
            message.Field("via_bot").ValueKind == JsonValueKind.Object)
            return null;

        bool direct = chat.Text("type") == "private";
        if (direct && (sender != peer || !UnambiguousTopic(message)) || !direct && peer >= 0)
            return null;
        TelegramVoice? voice = null;
        if (message.Field("voice").ValueKind == JsonValueKind.Object)
        {
            if (text != null || Settings.VoiceRoute == null || speech == null ||
                TelegramVoice.Parse(message.Field("voice"), Settings.VoiceRoute.Id) is not { } note)
                return null;
            voice = note;
            text = message.Text("caption") ?? "";
        }
        else if (string.IsNullOrWhiteSpace(text))
            return null;

        bool mentioned = false;
        string original = text;
        text = text.Trim();
        if (!string.IsNullOrEmpty(_username))
        {
            string handle = "@" + _username;
            int wordEnd = text.IndexOfAny([' ', '\n', '\t', '\r']);
            string first = wordEnd < 0 ? text : text[..wordEnd];
            if (first.Equals(handle, StringComparison.OrdinalIgnoreCase))
            {
                mentioned = true;
                text = text[first.Length..].TrimStart();
            }
            else if (first.StartsWith('/') && first.Contains('@'))
            {
                if (!first.EndsWith(handle, StringComparison.OrdinalIgnoreCase))
                    return null;
                mentioned = true;
                text = first[..^handle.Length] + text[first.Length..];
            }
        }
        string? topic = message.True("is_topic_message") && message.Number("message_thread_id") is > 0
            ? message.Number("message_thread_id")!.Value.ToString(CultureInfo.InvariantCulture)
            : null;
        var input = new IncomingMessage("telegram", BotId, sender.ToString(CultureInfo.InvariantCulture), peer.ToString(CultureInfo.InvariantCulture),
            topic, messageId.ToString(CultureInfo.InvariantCulture), text, direct, mentioned) { Voice = voice };
        if (!TransferControl.Reserved(text)) return AddressedControl(text) ? null : input;
        if (voice != null || !PlainControl(message, original)) return null;
        if (!direct) return input;
        input = input with { TransferSentAt = message.Number("date") };
        return Fresh(input) ? input with { TransferProof = Proof(input) } : null;
    }

    protected override Task SendChunkAsync(IncomingMessage message, string text, bool first, CancellationToken token) =>
        CallAsync("sendMessage", new
        {
            chat_id = long.Parse(message.ChatId, CultureInfo.InvariantCulture),
            message_thread_id = message.ThreadId is { } thread ? long.Parse(thread, CultureInfo.InvariantCulture) : (long?)null,
            text,
            link_preview_options = new { is_disabled = true }
        }, token);
}
