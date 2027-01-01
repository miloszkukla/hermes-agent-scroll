using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Hermes.Messaging;

/// <summary>Text messages from an operator-managed signal-cli HTTP daemon.</summary>
internal sealed partial class SignalAdapter(AdapterSettings settings, HttpClient client) : PlatformAdapter(settings, client, 8_000)
{
    private string? _lastEventId;
    private string Api => Settings.Server!.AbsoluteUri + "api/v1/";

    internal override async Task IdentifyAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Api + "check");
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        CheckStatus(response);
        BotId = Settings.Account!;
    }

    private static void CheckStatus(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.OK)
            return;
        if ((int)response.StatusCode is >= 300 and < 500 && response.StatusCode != HttpStatusCode.TooManyRequests)
            throw new ConfigurationFailure();
        throw new HttpRequestException("Signal daemon unavailable.");
    }

    internal override async Task ListenAsync(Action<IncomingMessage> offer, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Api + "events?account=" + Uri.EscapeDataString(BotId));
        request.Headers.Add("Accept", "text/event-stream");
        if (_lastEventId != null)
            request.Headers.Add("Last-Event-ID", _lastEventId);
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        CheckStatus(response);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        ListenerReady?.Invoke();
        string? pendingId = null, kind = null;
        await foreach (string line in Lines(stream, token).ConfigureAwait(false))
        {
            if (line.Length == 0)
            {
                pendingId = kind = null;
                continue;
            }
            if (line.StartsWith("id:", StringComparison.Ordinal))
            {
                string id = line[3..].Trim();
                pendingId = id.Length is > 0 and <= 256 && id.All(c => c is >= '!' and <= '~') ? id : null;
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal))
                kind = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                // signal-cli emits one complete JSON object per data line.
                if (kind is null or "receive" or "message")
                {
                    IncomingMessage? input;
                    try { input = Parse(JsonElement.Parse(line.AsSpan(5))); }
                    catch (JsonException) { input = null; }
                    if (input != null && Settings.Permits(input, BotId))
                        offer(input);
                }
                // Never confirm an id-only truncated frame or a failed admission.
                if (pendingId != null)
                    _lastEventId = pendingId;
                pendingId = kind = null;
            }
        }
    }

    private static async IAsyncEnumerable<string> Lines(Stream stream, [EnumeratorCancellation] CancellationToken token)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var line = new MemoryStream();
        var buffer = new byte[16_384];
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromMinutes(3));
            int count = await stream.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
            if (count == 0)
                yield break;
            int start = 0;
            while (start < count)
            {
                int end = Array.IndexOf(buffer, (byte)'\n', start, count - start);
                int length = (end == -1 ? count : end) - start;
                if (line.Length + length > 1024 * 1024)
                    throw new IOException("Oversized Signal event.");
                line.Write(buffer, start, length);
                if (end == -1)
                    break;
                yield return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r');
                line.SetLength(0);
                start = end + 1;
            }
        }
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9])@(\+[0-9]+)(?![A-Za-z0-9])")]
    private static partial Regex NumberMention();

    internal IncomingMessage? Parse(JsonElement envelope)
    {
        var e = envelope.Field("envelope") is { ValueKind: JsonValueKind.Object } wrapped ? wrapped : envelope;
        if (envelope.Text("account") is { } account && account != BotId ||
            e.Text("account") is { } sourceAccount && sourceAccount != BotId ||
            e.Field("syncMessage").ValueKind == JsonValueKind.Object ||
            e.Field("storyMessage").ValueKind == JsonValueKind.Object ||
            e.Field("editMessage").ValueKind == JsonValueKind.Object)
            return null;
        var data = e.Field("dataMessage");
        if (data.Text("message") is not { Length: > 0 } text || data.True("viewOnce") ||
            (e.Number("timestamp") ?? data.Number("timestamp")) is not long timestamp || timestamp <= 0)
            return null;

        string? sender = AdapterSettings.SignalIdentity(e.Text("sourceNumber"));
        string? uuid = AdapterSettings.SignalIdentity(e.Text("sourceUuid"));
        sender ??= AdapterSettings.SignalIdentity(e.Text("source")) ?? uuid;
        if (sender == null || sender == BotId || uuid == BotId ||
            Settings.AccountUuid is { Length: > 0 } own && (sender == own || uuid == own))
            return null;
        if (!Settings.Users.Contains(sender) && uuid != null && Settings.Users.Contains(uuid))
            sender = uuid;

        var group = data.Field("groupInfo");
        bool direct = group.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;
        string? chat = direct ? sender : AdapterSettings.SignalGroup(group.Text("groupId") ?? "");
        if (chat == null)
            return null;
        bool mentioned = false;
        if (!direct)
        {
            var mentions = data.Field("mentions");
            if (mentions.ValueKind == JsonValueKind.Array)
                mentioned = mentions.EnumerateArray().Any(m => m.Text("number") == BotId ||
                    Settings.AccountUuid is { Length: > 0 } id && string.Equals(m.Text("uuid"), id, StringComparison.OrdinalIgnoreCase));
            if (mentioned)
                text = text.Replace('\uFFFC', ' ');
            text = NumberMention().Replace(text, match =>
            {
                if (match.Groups[1].Value != BotId)
                    return match.Value;
                mentioned = true;
                return " ";
            });
        }
        // Sender is part of the receipt because distinct participants can send
        // to the same group within the same millisecond.
        string eventId = sender + "/" + timestamp.ToString(CultureInfo.InvariantCulture);
        return new("signal", BotId, sender, chat, null, eventId, text.Trim(), direct, mentioned);
    }

    protected override async Task SendChunkAsync(IncomingMessage message, string text, bool first, CancellationToken token)
    {
        var parameters = new Dictionary<string, object> { ["account"] = BotId, ["message"] = text };
        if (message.Direct && message.ChatId == message.SenderId)
            parameters["recipient"] = new[] { message.SenderId };
        else if (!message.Direct && message.ChatId.StartsWith("group:", StringComparison.Ordinal))
            parameters["groupId"] = message.ChatId[6..];
        else
            throw new ConfigurationFailure();
        string id = Guid.NewGuid().ToString("N");
        var response = await RequestAsync(Api + "rpc", new { jsonrpc = "2.0", method = "send", @params = parameters, id },
            token).ConfigureAwait(false);
        var results = response.Field("result").Field("results");
        if (response.Text("jsonrpc") != "2.0" || response.Text("id") != id ||
            response.Field("error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            response.Field("result").ValueKind != JsonValueKind.Object ||
            results.ValueKind == JsonValueKind.Array && results.EnumerateArray().Any(row => row.Text("type") != "SUCCESS"))
            throw new HttpRequestException("Signal send was not confirmed.");
    }
}
