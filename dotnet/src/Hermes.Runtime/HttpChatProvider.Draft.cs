using System.Text;
using Hermes.Core;

namespace Hermes.Runtime;

public sealed partial class HttpChatProvider
{
    /// <summary>One reviewed, text-only generation. Report known or unknown usage once after dispatch.</summary>
    public async Task<string> CompleteDraftAsync(IReadOnlyList<ChatMessage> messages, Action<TokenUsage> usage,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(usage);
        token.ThrowIfCancellationRequested();
        if (_options.AllowRequestRetries || _options.FastWindow != null || !string.IsNullOrEmpty(_options.ReasoningEffort) ||
            _options.MaxOutputTokens > 2048 || string.IsNullOrWhiteSpace(_options.Model))
            throw new InvalidOperationException("Drafts require a bounded normal request with retries and reasoning disabled.");
        if (messages is not [{ Role: "system" } system, { Role: "user" } user] ||
            !Plain(system) || !Plain(user))
            throw new ArgumentException("Drafts require only the instruction and a quoted objective.");

        var meter = new DraftUsage(_options.Kind);
        var decoder = new DraftResponse(_options.Kind, meter);
        string? text = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(IdleTimeout);
        try
        {
            var body = ProviderRequest.Create(_options, [system, user], []);
            using var response = await SendAsync(_endpoint, body, lifetime.Token, draft: meter).ConfigureAwait(false);
            await ReadDraftAsync(response.Content, decoder, !response.IsSuccessStatusCode, lifetime.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                text = decoder.Finish();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Provider, connection and JSON diagnostics may include request or response content.
            text = null;
        }
        if (meter.Dispatched)
        {
            try { usage(meter.Result()); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { text = null; }
        }
        token.ThrowIfCancellationRequested();
        return text ?? throw new InvalidDataException("A complete, consistent draft response was not available.");

        static bool Plain(ChatMessage row) => row.Content is { Length: > 0 and <= 16_384 } &&
            row == new ChatMessage(row.Role, row.Content);
    }

    private static async Task ReadDraftAsync(HttpContent content, DraftResponse decoder, bool failed, CancellationToken token)
    {
        const int maxBytes = 2 * 1024 * 1024;
        string? media = content.Headers.ContentType?.MediaType;
        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(new ResponseStream(stream, maxBytes), new UTF8Encoding(false, true),
            detectEncodingFromByteOrderMarks: false);
        if (media?.Equals("application/json", StringComparison.OrdinalIgnoreCase) == true ||
            media?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) == true)
        {
            decoder.Frame(await reader.ReadToEndAsync(token).ConfigureAwait(false), null, failed);
            return;
        }
        if (media?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) != true)
            throw new InvalidDataException();

        // Honor SSE event boundaries. A trailing unterminated event is not a
        // confirmed final response. Read through EOF to detect contradictory tails.
        var data = new StringBuilder();
        string? label = null;
        int lines = 0;
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (++lines > 32_768) throw new InvalidDataException();
            if (lines == 1 && line.StartsWith('\ufeff')) line = line[1..];
            if (line.Length == 0)
            {
                if (data.Length > 0) decoder.Frame(data.ToString(0, data.Length - 1), label ?? "message", failed);
                else if (label != null) throw new InvalidDataException();
                data.Clear();
                label = null;
                continue;
            }
            if (line[0] == ':') continue;
            int colon = line.IndexOf(':');
            if (colon < 1) throw new InvalidDataException();
            var value = line[(colon + 1)..];
            if (value.StartsWith(' ')) value = value[1..];
            switch (line[..colon])
            {
                case "event" when label == null && value.Length is > 0 and <= 96:
                    label = value;
                    break;
                case "data":
                    data.Append(value).Append('\n');
                    break;
                case "id" or "retry":
                    break;
                default:
                    throw new InvalidDataException();
            }
        }
        if (data.Length != 0 || label != null) throw new InvalidDataException();
    }
}
