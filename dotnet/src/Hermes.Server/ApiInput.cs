using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Features;

namespace Hermes.Server;

internal sealed class ApiError(string message, int status = 400, string code = "invalid_request",
    string type = "invalid_request_error") : Exception(message)
{
    internal int Status => status;
    internal bool Paused => code == "dispatch_paused";
    internal object Body => new { error = new { message = Message, type, code } };
    internal static ApiError Missing(string item) => new($"{item} not found.", 404, "not_found");
    internal static ApiError Conflict(string message) => new(message, 409, "conflict");
    internal static ApiError Unauthorized() =>
        new("Invalid gateway API key.", 401, "gateway_auth_failed", "gateway_auth_error");

    // Provider exceptions can include URLs, prompts and credentials. Only return controlled messages.
    internal static ApiError From(Exception failure) => failure switch
    {
        ApiError error => error,
        Hermes.Application.DispatchPausedException or Hermes.Routines.RoutinePausedException =>
            new("New work is paused.", 503, "dispatch_paused", "server_error"),
        BadHttpRequestException bad => new("Invalid request body.", bad.StatusCode),
        JsonException => new("Expected a JSON object with unique property names."),
        KeyNotFoundException => Missing("Resource"),
        Microsoft.Data.Sqlite.SqliteException => new("Local storage is unavailable.", 503, "storage_unavailable", "server_error"),
        ArgumentException or FormatException or InvalidDataException or TimeZoneNotFoundException =>
            new("One or more fields are invalid."),
        InvalidOperationException or IOException => Conflict("The requested resource is busy or unavailable."),
        _ => new("The server could not process this request.", 500, "server_error", "server_error")
    };
}

internal static class ApiInput
{
    internal static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static async Task<JsonElement> BodyAsync(this HttpContext context, bool optional = false, int? limit = null)
    {
        if (optional && context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false)
            return JsonSerializer.SerializeToElement(new { });
        if (!context.Request.HasJsonContentType())
            throw new ApiError("Use application/json.", 415, "unsupported_media_type");
        var options = new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false };
        JsonDocument document;
        if (limit is { } maximum)
        {
            // Read at most one byte past the application limit. Exceeding a transport limit
            // can reset a chunked upload before the caller receives the 413 response.
            if (context.Request.ContentLength > maximum) throw new ApiError("Request body too large.", 413);
            var buffer = new byte[maximum + 1];
            int count = await context.Request.Body.ReadAtLeastAsync(buffer, buffer.Length,
                throwOnEndOfStream: false, cancellationToken: context.RequestAborted);
            if (count > maximum) throw new ApiError("Request body too large.", 413);
            document = JsonDocument.Parse(buffer.AsMemory(0, count), options);
        }
        else document = await JsonDocument.ParseAsync(context.Request.Body, options, context.RequestAborted);
        using var owner = document;
        var body = document.RootElement;
        if (body.ValueKind != JsonValueKind.Object)
            throw new ApiError("Expected a JSON object.");
        return body.Clone();
    }

    internal static string Route(this HttpContext context, string name = "id") =>
        (string)context.Request.RouteValues[name]!;

    internal static string? Header(this HttpContext context, string name, int maximum = 256)
    {
        if (!context.Request.Headers.TryGetValue(name, out var value)) return null;
        if (value.Count != 1 || string.IsNullOrWhiteSpace(value[0]) || value[0]!.Length > maximum ||
            value[0]!.Any(c => c is < ' ' or > '~'))
            throw new ApiError($"Invalid {name} header.");
        return value[0];
    }

    internal static int Number(this HttpContext context, string key, int fallback, int min, int max)
    {
        if (!context.Request.Query.TryGetValue(key, out var raw)) return fallback;
        return int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int value) &&
            value >= min && value <= max ? value : throw new ApiError($"Invalid {key} parameter.");
    }

    internal static bool Flag(this HttpContext context, string key, bool fallback = false)
    {
        if (!context.Request.Query.TryGetValue(key, out var raw)) return fallback;
        return raw.ToString().ToLowerInvariant() switch
        {
            "1" or "true" => true,
            "0" or "false" => false,
            _ => throw new ApiError($"Invalid {key} parameter.")
        };
    }

    internal static JsonElement Field(this JsonElement body, string key)
    {
        if (body.ValueKind != JsonValueKind.Object) throw new ApiError("Expected an object.");
        return body.TryGetProperty(key, out var value) ? value : default;
    }

    internal static bool Empty(this JsonElement value) =>
        value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;

    internal static string? String(this JsonElement body, string key, int maximum = 256)
    {
        var field = body.Field(key);
        if (field.Empty()) return null;
        if (field.ValueKind != JsonValueKind.String || field.GetString() is not { } value ||
            value.Length > maximum || value.Contains('\0'))
            throw new ApiError($"Invalid {key} field.");
        return value;
    }

    internal static bool? Boolean(this JsonElement body, string key)
    {
        var field = body.Field(key);
        if (field.Empty()) return null;
        if (field.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ApiError($"{key} must be a boolean.");
        return field.GetBoolean();
    }

    internal static int? Integer(this JsonElement body, string key)
    {
        var field = body.Field(key);
        if (field.Empty()) return null;
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt32(out int value))
            throw new ApiError($"{key} must be an integer.");
        return value;
    }

    internal static void AllowOnly(this JsonElement body, params ReadOnlySpan<string> keys)
    {
        foreach (var field in body.EnumerateObject())
            if (!keys.Contains(field.Name))
                throw new ApiError("Unsupported field in this request.");
    }
}
