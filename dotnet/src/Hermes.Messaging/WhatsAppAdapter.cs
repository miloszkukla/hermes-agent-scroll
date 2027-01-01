using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Hermes.Messaging;

/// <summary>Client of an existing, paired Hermes Baileys bridge. Never starts or pairs a device.</summary>
internal sealed partial class WhatsAppAdapter(AdapterSettings settings, HttpClient client) : PlatformAdapter(settings, client, 4_096)
{
    private readonly SemaphoreSlim _requests = new(1, 1);
    private string Api => Settings.Server!.AbsoluteUri;
    private AuthenticationHeaderValue Authorization => new("Bearer", Settings.Token);

    internal override async Task IdentifyAsync(CancellationToken token)
    {
        await CheckedRequestAsync(null, null, token).ConfigureAwait(false);
        string session = OperatingSystem.IsWindows() ? Settings.SessionPath!.ToUpperInvariant() : Settings.SessionPath!;
        BotId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(session)));
    }

    private async Task VerifyListenerAsync(CancellationToken token)
    {
        // Match upstream bridge_auth.js. This request must never carry the bearer.
        string nonce = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24));
        JsonElement response;
        try
        {
            response = await RequestAsync(Api + "auth-proof", null, token, configureHeaders:
                headers => headers.Add("X-Hermes-Bridge-Challenge", nonce)).ConfigureAwait(false);
        }
        catch (PlatformFailure ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new ConfigurationFailure();
        }
        if (!ValidProof(Settings.Token, nonce, response.Text("authProof")))
            throw new ConfigurationFailure();
    }

    internal static bool ValidProof(string token, string nonce, string? proof)
    {
        if (proof is not { Length: 64 })
            return false;
        byte[] expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(nonce));
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Convert.ToHexStringLower(expected)),
            Encoding.UTF8.GetBytes(proof));
    }

    private async Task<JsonElement> CheckedRequestAsync(string? endpoint, object? body, CancellationToken token)
    {
        await _requests.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // A different process can acquire a loopback port after a disconnect.
            // Verify the listener and session again before polling or sending.
            await VerifyListenerAsync(token).ConfigureAwait(false);
            var health = await RequestAsync(Api + "health", null, token, Authorization).ConfigureAwait(false);
            if (!string.Equals(health.Text("session"), Settings.SessionPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new ConfigurationFailure();
            if (health.Text("status") != "connected" || health.Field("healthy").ValueKind == JsonValueKind.False ||
                health.Field("decrypt").Text("state") == "failing")
                throw new HttpRequestException("WhatsApp bridge is not ready.");
            return endpoint == null ? health :
                await RequestAsync(Api + endpoint, body, token, Authorization).ConfigureAwait(false);
        }
        finally { _requests.Release(); }
    }

    internal override async Task ListenAsync(Action<IncomingMessage> offer, CancellationToken token)
    {
        while (true)
        {
            await PollOnceAsync(offer, token).ConfigureAwait(false);
            ListenerReady?.Invoke();
            await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
        }
    }

    internal async Task PollOnceAsync(Action<IncomingMessage> offer, CancellationToken token)
    {
        var messages = await CheckedRequestAsync("messages", null, token).ConfigureAwait(false);
        if (messages.ValueKind != JsonValueKind.Array)
            throw new JsonException();
        foreach (var e in messages.EnumerateArray())
            if (Parse(e) is { } input && Settings.Permits(input, BotId))
                offer(input);
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9])@\+?([0-9]+)(?![A-Za-z0-9])")]
    private static partial Regex NumberMention();

    private static IEnumerable<string> Ids(JsonElement entries)
    {
        if (entries.ValueKind == JsonValueKind.Array)
            foreach (var item in entries.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && AdapterSettings.WhatsAppIdentity(item.GetString()) is { } id)
                    yield return id;
    }

    internal IncomingMessage? Parse(JsonElement e)
    {
        if (e.Text("event") != null || e.True("fromOwner") || e.True("fromMe") || e.Field("readReceiptKey").True("fromMe") ||
            e.True("hasMedia") || e.Text("nativeType") is not (null or "" or "conversation" or "extendedTextMessage") ||
            e.Text("body") is not { Length: > 0 } text || e.Text("messageId") is not { Length: > 0 } id ||
            e.Text("chatId") is not { Length: > 0 } chat || e.Field("isGroup").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            AdapterSettings.WhatsAppIdentity(e.Text("senderId")) is not { } sender)
            return null;
        var botIds = Ids(e.Field("botIds")).ToHashSet(StringComparer.Ordinal);
        if (botIds.Count == 0 || botIds.Contains(sender))
            return null;

        bool direct = !e.True("isGroup");
        bool mentioned = false;
        if (direct)
        {
            if (AdapterSettings.WhatsAppIdentity(chat) is not { } peer || botIds.Contains(peer))
                return null;
            // Baileys can supply a LID chat and the sender's resolved phone
            // identity. Route directly to the approved phone in that case.
            if (peer != sender && !(peer.EndsWith("@lid", StringComparison.Ordinal) &&
                sender.EndsWith("@s.whatsapp.net", StringComparison.Ordinal)))
                return null;
            chat = sender;
        }
        else
        {
            if (AdapterSettings.WhatsAppGroup(chat) == null)
                return null;
            mentioned = Ids(e.Field("mentionedIds")).Any(botIds.Contains);
            text = NumberMention().Replace(text, match =>
            {
                string number = match.Groups[1].Value;
                if (!botIds.Contains(number + "@s.whatsapp.net") && !botIds.Contains(number + "@lid"))
                    return match.Value;
                mentioned = true;
                return " ";
            });
        }
        return new("whatsapp", BotId, sender, chat, null, id, text.Trim(), direct, mentioned);
    }

    protected override async Task SendChunkAsync(IncomingMessage message, string text, bool first, CancellationToken token)
    {
        if (message.Direct ? message.ChatId != message.SenderId : AdapterSettings.WhatsAppGroup(message.ChatId) == null)
            throw new ConfigurationFailure();
        var result = await CheckedRequestAsync("send", new
        {
            chatId = message.ChatId,
            message = text,
            replyTo = first ? message.EventId : null
        }, token).ConfigureAwait(false);
        if (!result.True("success"))
            throw new HttpRequestException("WhatsApp send was not confirmed.");
    }
}
