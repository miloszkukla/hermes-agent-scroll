using System.Globalization;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Text.Json;

namespace Hermes.Runtime;

/// <summary>Inspect a bounded rejection for retry hints and optional usage, never expose provider text.</summary>
internal sealed class ProviderCooldown
{
    private enum Format { RetryAfter, Milliseconds, Seconds, Instant, Bucket }
    private const int BodyLimit = 16 * 1024;
    private const int DisplayLimit = 14 * 86400;
    private const DateTimeStyles Styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal |
        DateTimeStyles.AllowWhiteSpaces;
    private static readonly string[] HttpDates = ["r", "dddd, dd-MMM-yy HH:mm:ss 'GMT'", "ddd MMM d HH:mm:ss yyyy"];
    private static readonly string[] IsoDates = ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];
    private decimal? _seconds;
    private bool _invalid;

    internal bool ReplayBlocked { get; private set; }

    internal TimeSpan? RetryDelay
    {
        get
        {
            if (ReplayBlocked || _seconds > 5 || _invalid) return null;
            // Keep the existing one-second backoff when there is no useful cooldown.
            return TimeSpan.FromMilliseconds((int)decimal.Ceiling((_seconds ?? 1) * 1000));
        }
    }

    internal string Hint
    {
        get
        {
            if (_seconds is not { } seconds) return "";
            if (seconds > DisplayLimit) return " The provider requested an extended wait.";
            var (size, unit) = seconds switch
            {
                > 86400 => (86400, "day"),
                > 3600 => (3600, "hour"),
                > 60 => (60, "minute"),
                _ => (1, "second")
            };
            int count = (int)decimal.Ceiling(seconds / size);
            return $" The provider suggests waiting about {count} {unit}{(count == 1 ? "" : "s")}.";
        }
    }

    internal static async Task<ProviderCooldown> ReadAsync(HttpResponseMessage response, CancellationToken token,
        ProviderUsage? accounting = null)
    {
        token.ThrowIfCancellationRequested();
        var result = new ProviderCooldown();
        if (!result.Header(response.Headers, "retry-after-ms", Format.Milliseconds))
            result.Header(response.Headers, "Retry-After", Format.RetryAfter);
        var media = response.Content.Headers.ContentType?.MediaType;
        bool events = accounting != null && media?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true;
        if (events || media?.Equals("application/json", StringComparison.OrdinalIgnoreCase) == true ||
            media?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) == true)
            await result.ReadBodyAsync(response.Content, token, accounting, events).ConfigureAwait(false);
        if (result._seconds == null && !result.ReplayBlocked)
            result.VendorHint(response.Headers);
        token.ThrowIfCancellationRequested();
        return result;
    }

    private void VendorHint(HttpResponseHeaders headers)
    {
        if (!Header(headers, "x-ratelimit-reset", Format.Instant) &&
            !Header(headers, "x-ratelimit-reset-requests", Format.Bucket) &&
            !Header(headers, "x-ratelimit-reset-tokens", Format.Bucket) &&
            !Header(headers, "anthropic-ratelimit-requests-reset", Format.Bucket))
            Header(headers, "anthropic-ratelimit-tokens-reset", Format.Bucket);
        // A per-bucket estimate can postpone the normal backoff, never shorten it.
        if (_seconds < 1) _seconds = 1;
    }

    private bool Header(HttpResponseHeaders headers, string key, Format format)
    {
        if (!headers.NonValidated.TryGetValues(key, out var values)) return false;
        return values.Count == 1 ? Parse(values.First(), format) : Invalid();
    }

    private async Task ReadBodyAsync(HttpContent content, CancellationToken token, ProviderUsage? accounting, bool events)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMilliseconds(250));
        try
        {
            if (content.Headers.ContentLength == 0) return;
            if (content.Headers.ContentLength > BodyLimit)
            {
                ReplayBlocked = true;
                return;
            }
            await content.LoadIntoBufferAsync(BodyLimit, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            byte[] data = await content.ReadAsByteArrayAsync(limit.Token).ConfigureAwait(false);
            if (data.Length == 0) return;
            var options = new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false };
            if (events)
            {
                ReplayBlocked = true;
                using var buffer = new MemoryStream(data, writable: false);
                await foreach (var item in SseParser.Create(buffer).EnumerateAsync(limit.Token).ConfigureAwait(false))
                {
                    if (item.Data.AsSpan().Trim().SequenceEqual("[DONE]")) break;
                    if (string.IsNullOrWhiteSpace(item.Data)) continue;
                    using var frame = JsonDocument.Parse(item.Data, options);
                    var value = frame.RootElement;
                    accounting!.Observe(value, value.Text("type") ?? item.EventType, streaming: true, includePartial: true);
                }
                return;
            }
            using var json = JsonDocument.Parse(data, options);
            var root = json.RootElement;
            accounting?.Observe(root, root.Text("type"), streaming: false, includePartial: true);
            // Even a valid, short Retry-After cannot authorize replay of a generation.
            if (root.ValueKind != JsonValueKind.Object || root.Field("choices").ValueKind == JsonValueKind.Array ||
                root.Field("output").ValueKind == JsonValueKind.Array || root.Field("usage").ValueKind == JsonValueKind.Object ||
                root.Text("object") is "chat.completion" or "chat.completion.chunk" or "response" ||
                root.Text("type") is "message" or "message_start" or "message_delta" or "message_stop" or
                    "content_block_start" or "content_block_delta" or "content_block_stop" ||
                root.Text("type")?.StartsWith("response.", StringComparison.Ordinal) == true)
            {
                ReplayBlocked = true;
                return;
            }
            if (_seconds != null) return;
            var nested = root.Field("error");
            if (Reset(nested) || Reset(root) || Field(nested, "retry_after", Format.RetryAfter)) return;
            Field(root, "retry_after", Format.RetryAfter);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Error payloads and transport exceptions may contain credentials. Retain the HTTP
            // status and let only the caller's own cancellation take precedence.
            token.ThrowIfCancellationRequested();
            ReplayBlocked = true;
        }
    }

    private bool Reset(JsonElement payload) =>
        Field(payload, "resets_at", Format.Instant) || Field(payload, "reset_at", Format.Instant) ||
        Field(payload, "resets_in_seconds", Format.Seconds);

    private bool Field(JsonElement payload, string key, Format format) => payload.Field(key) switch
    {
        { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => false,
        { ValueKind: JsonValueKind.Number } number => Parse(number.GetRawText(), format),
        { ValueKind: JsonValueKind.String } text => Parse(text.GetString()!, format),
        _ => Invalid()
    };

    private bool Parse(string text, Format format)
    {
        if (text.Length > 96) return Invalid();
        text = text.Trim();
        if (text.Length == 0) return Invalid();
        decimal seconds;
        if (text.All(ch => char.IsAsciiDigit(ch) || ch == '.') &&
            decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
        {
            seconds = format switch
            {
                Format.Instant => (number >= 100_000_000_000m ? number / 1000 : number) -
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000m,
                Format.Milliseconds when number > 0 => Math.Max(1, number / 1000),
                _ => number
            };
        }
        else if (format == Format.Bucket && Duration(text.ToLowerInvariant(), out var duration))
            seconds = duration;
        else if (format is Format.RetryAfter or Format.Instant or Format.Bucket &&
            (DateTimeOffset.TryParseExact(text, HttpDates, CultureInfo.InvariantCulture, Styles, out var stamp) ||
                format is Format.Instant or Format.Bucket && DateTimeOffset.TryParseExact(text, IsoDates, CultureInfo.InvariantCulture, Styles, out stamp)))
            seconds = (stamp - DateTimeOffset.UtcNow).Ticks / (decimal)TimeSpan.TicksPerSecond;
        else return Invalid();
        if (seconds <= 0) return false;
        _seconds = seconds;
        return true;
    }

    // A strict descending sequence of hours, minutes, seconds and milliseconds, e.g. 1h2m3s.
    private static bool Duration(ReadOnlySpan<char> text, out decimal seconds)
    {
        seconds = 0;
        decimal previous = decimal.MaxValue;
        while (!text.IsEmpty)
        {
            int end = text.IndexOfAnyExcept("0123456789.");
            if (end <= 0 || text[0] == '.' || text[end - 1] == '.' ||
                !decimal.TryParse(text[..end], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
                return false;
            text = text[end..];
            decimal unit = text switch
            {
                ['h', ..] => 3600,
                ['m', 's', ..] => 0.001m,
                ['m', ..] => 60,
                ['s', ..] => 1,
                _ => 0
            };
            if (unit == 0 || unit >= previous) return false;
            previous = unit;
            seconds += Math.Min(number, (DisplayLimit + 1) * 1000m) * unit;
            text = text[(unit < 1 ? 2 : 1)..];
        }
        return true;
    }

    private bool Invalid()
    {
        _invalid = true;
        return false;
    }
}
