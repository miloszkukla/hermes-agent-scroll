using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace Hermes.Server;

internal sealed partial class WebhookRoutes
{
    private const int MaxPrompt = 16_384;

    internal async Task DispatchAsync(HttpContext context, string? path, TurnService turns)
    {
        var request = context.Request;
        if (path is not { Length: > 1 } || path[0] != '/' || request.QueryString.HasValue ||
            !_routes.TryGetValue(path[1..], out var route))
            throw ApiError.Missing("Webhook");

        var options = route.Options;
        var body = await ReadBodyAsync(context, options.MaxBodyBytes);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var delivery = route.Signature.Authenticate(request.Headers, body, now);
        if (delivery == null) throw ApiError.Missing("Webhook");
        if (!route.AdmitAttempt(now))
        {
            context.Response.Headers.RetryAfter = "60";
            throw new ApiError("Webhook rate limit exceeded.", 429, "rate_limit_exceeded");
        }

        var payload = await DecodeAsync(context, body);
        var header = options.Signature switch
        {
            "github" => context.Header("X-GitHub-Event", 128),
            "gitlab" => context.Header("X-GitLab-Event", 128),
            _ => null
        };
        var name = path[1..];
        var (eventType, matched, prompt) = Evaluate(name, options, payload, header);
        if (!matched)
        {
            await context.Response.WriteAsJsonAsync(new { status = "ignored", @event = eventType });
            return;
        }

        var identity = ApiInput.Hash($"{name}\n{delivery}");
        bool accepted;
        try
        {
            accepted = turns.StartWebhook(identity, name, prompt, TimeSpan.FromSeconds(options.TimeoutSeconds),
                context.RequestAborted);
        }
        catch (Exception ex) when (ex is ApiError { Status: 429 or 503 } or Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            context.Response.Headers.RetryAfter = "1";
            throw new ApiError("Webhook admission unavailable. Retry this delivery.", 503, "unavailable");
        }
        if (!accepted)
        {
            await context.Response.WriteAsJsonAsync(new { status = "duplicate", delivery_id = delivery });
            return;
        }
        context.Response.StatusCode = StatusCodes.Status202Accepted;
        await context.Response.WriteAsJsonAsync(new
        {
            status = "accepted", route = name, @event = eventType, delivery_id = delivery
        });
    }

    private static WebhookPreview Evaluate(string name, Definition options, JsonElement payload, string? header)
    {
        string eventType = header ?? Text(payload.Field("event_type")) ?? Text(payload.Field("type")) ?? "unknown";
        if (!ValidEvent(eventType) || header?.Any(c => c is < ' ' or > '~') == true)
            throw new ApiError("Invalid webhook event.");
        if (options.Events is { Length: > 0 } && !options.Events.Contains(eventType, StringComparer.Ordinal))
            return new(eventType, false, "");
        return new(eventType, true, Render(options.Prompt, payload, eventType, name));
    }

    internal static WebhookPreview Preview(WebhookRoute route, string json, string? eventHeader)
    {
        Validate(route);
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            if (Encoding.UTF8.GetByteCount(json) > route.MaxBodyBytes) throw TooLarge();
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException();
            return Evaluate(route.Name, DefinitionOf(route), document.RootElement,
                route.Signature is "github" or "gitlab" ? eventHeader : null);
        }
        catch (ApiError error)
        {
            throw new ArgumentException(error.Message);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new ArgumentException("Use one valid sample JSON object with unique property names.");
        }
    }

    private static async Task<byte[]> ReadBodyAsync(HttpContext context, int limit)
    {
        var request = context.Request;
        if (request.ContentLength > limit) throw TooLarge();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var result = new MemoryStream((int)(request.ContentLength ?? 0));
        var buffer = new byte[16_384];
        try
        {
            while (await request.Body.ReadAsync(buffer, timeout.Token) is > 0 and var count)
            {
                if (result.Length + count > limit) throw TooLarge();
                result.Write(buffer, 0, count);
            }
            return result.ToArray();
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            throw new ApiError("Webhook body timeout.", 408, "request_timeout");
        }
    }

    private static async Task<JsonElement> DecodeAsync(HttpContext context, byte[] body)
    {
        var request = context.Request;
        if (request.Headers.ContentEncoding.Count == 0)
        {
            if (request.HasJsonContentType())
            {
                using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw new ApiError("Expected a JSON object.");
                return doc.RootElement.Clone();
            }
            if (request.ContentType?.Split(';', 2)[0].Trim().Equals(
                    "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true)
            {
                using var reader = new FormReader(new UTF8Encoding(false, true).GetString(body))
                {
                    ValueCountLimit = 128,
                    KeyLengthLimit = 256,
                    ValueLengthLimit = 1_048_576
                };
                var fields = await reader.ReadFormAsync(context.RequestAborted);
                if (fields.Count == 0 || fields.Any(pair => pair.Value.Count != 1 || string.IsNullOrEmpty(pair.Key)))
                    throw new ApiError("Expected unique webhook form fields.");
                return JsonSerializer.SerializeToElement(fields.ToDictionary(f => f.Key, f => f.Value[0]));
            }
        }
        throw new ApiError("Use uncompressed JSON or form data.", 415, "unsupported_media_type");
    }

    private static string? Text(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // Render one pass only. A payload cannot introduce more placeholders, code or commands.
    private static string Render(string template, JsonElement payload, string eventType, string route)
    {
        if (string.IsNullOrWhiteSpace(template))
            template = $"Webhook event {{event_type}} on route {route}\n\n{{__raw__}}";
        var result = new StringBuilder();
        int start = 0;
        foreach (Match match in Placeholder().Matches(template))
        {
            result.Append(template, start, match.Index - start);
            var key = match.Groups[1].Value;
            var value = key switch
            {
                "event_type" => eventType,
                "__raw__" => payload.GetRawText(),
                _ => Resolve(key, payload) ?? match.Value
            };
            if (result.Length + value.Length > MaxPrompt) throw TooLarge();
            result.Append(value);
            start = match.Index + match.Length;
        }
        result.Append(template.AsSpan(start));
        if (result.Length > MaxPrompt) throw TooLarge();
        var prompt = result.ToString();
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Contains('\0'))
            throw new ApiError("The rendered webhook prompt is invalid.");
        return prompt;
    }

    private static string? Resolve(string key, JsonElement value)
    {
        foreach (var part in key.Split('.'))
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(part, out value)) return null;
        return Text(value) ?? value.GetRawText();
    }

    private static ApiError TooLarge() => new("Webhook content exceeds the configured limit.", 413, "payload_too_large");

    [GeneratedRegex(@"\{([a-zA-Z0-9_.]+)\}", RegexOptions.NonBacktracking)]
    private static partial Regex Placeholder();
}
