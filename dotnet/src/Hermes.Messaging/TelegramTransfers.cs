using System.Globalization;
using System.Text.Json;

namespace Hermes.Messaging;

internal sealed partial class TelegramAdapter
{
    private bool? _topicsEnabled;
    private bool? _userTopics;

    private static bool Unique(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return item.EnumerateObject().All(entry => seen.Add(entry.Name));
    }

    private static bool? Capability(JsonElement bot, string key) => bot.Field(key).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };

    private static bool UnambiguousTopic(JsonElement message)
    {
        if (message.Field("direct_messages_topic").ValueKind != JsonValueKind.Undefined) return false;
        return message.Field("is_topic_message").ValueKind switch
        {
            JsonValueKind.True => message.Number("message_thread_id") is > 0 and <= int.MaxValue,
            JsonValueKind.False or JsonValueKind.Undefined =>
                message.Field("message_thread_id").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null,
            _ => false
        };
    }

    private static bool PlainControl(JsonElement message, string text)
    {
        if (text.Length > 160 || text != text.Trim() || text.Any(char.IsControl) ||
            message.Field("message_thread_id").ValueKind == JsonValueKind.Null) return false;
        foreach (var property in message.EnumerateObject())
        {
            string key = property.Name;
            if (key.StartsWith("forward_", StringComparison.Ordinal) || key is "sender_chat" or "via_bot" or
                "sender_business_bot" or "business_connection_id" or "media_group_id" or "caption" or
                "voice" or "audio" or "animation" or "document" or "photo" or "sticker" or "video" or "video_note" or
                "is_automatic_forward" or "is_from_offline" or "guest_bot" or "via_business_bot")
                return false;
        }
        return true;
    }

    private static bool AddressedControl(string text)
    {
        text = text.TrimStart();
        if (!text.StartsWith('@')) return false;
        int end = text.IndexOfAny([' ', '\n', '\t', '\r']);
        return end > 0 && TransferControl.Reserved(text[end..]);
    }

    // Do not admit a delayed poll as a new request. Recheck at disclosure and publication as well.
    private static bool Fresh(IncomingMessage input)
    {
        if (TransferControl.Action(input.Text, out _) == null) return true;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return input.TransferSentAt >= now - 120 && input.TransferSentAt <= now;
    }

    private static string Proof(IncomingMessage input) =>
        IncomingMessage.Digest("telegram-control", input.ScopeId, input.EventId, input.Text,
            input.TransferSentAt?.ToString(CultureInfo.InvariantCulture));

    internal bool Permitted(IncomingMessage message, TelegramRecipient recipient) =>
        message.Direct && message.Voice == null && Settings.Report == null && Settings.Permits(message, BotId) &&
        Fresh(message) && message.TransferProof == Proof(message) && recipient.ScopeId == message.ScopeId &&
        recipient.Permitted(Settings.TransferCredentials, Settings.Token);

    internal string TopicStatus(TelegramRecipient recipient)
    {
        var route = recipient.ThreadId == null ? "the main private chat" : "a separate private topic";
        return $"This is {route}. Telegram topic support · {State(_topicsEnabled)}. " +
            $"User-created topics · {State(_userTopics)}. Each topic keeps its own history. Use /topic help.";

        static string State(bool? value) => value switch { true => "enabled", false => "disabled", _ => "unknown" };
    }

    // One explicit reply, no chunks or automatic retries. A missing or mismatched receipt is uncertain.
    internal async Task SendTransferAsync(TelegramRecipient recipient, string reply, Func<bool> admitOnce, CancellationToken token)
    {
        long chat = long.Parse(recipient.ChatId, CultureInfo.InvariantCulture);
        long? topic = recipient.ThreadId == null ? null : long.Parse(recipient.ThreadId, CultureInfo.InvariantCulture);
        var result = await CallAsync("sendMessage", new
        {
            chat_id = chat, message_thread_id = topic, text = reply, protect_content = true,
            link_preview_options = new { is_disabled = true }
        }, token, admitOnce).ConfigureAwait(false);
        var destination = result.Field("chat");
        if (!Unique(result) || !Unique(destination) || result.Number("message_id") is not > 0 ||
            destination.Number("id") != chat || destination.Text("type") != "private" ||
            !UnambiguousTopic(result) || result.Number("message_thread_id") != topic)
            throw new HttpRequestException("Unconfirmed Telegram control reply.");
    }
}
