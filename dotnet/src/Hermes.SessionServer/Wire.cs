using System.Security.Cryptography;
using System.Text.Json;

namespace Hermes.SessionServer;

// Only fixed protocol reasons cross the WebSocket. Storage, provider and I/O
// exceptions can carry sensitive paths, credentials and model output.
internal sealed class RpcFault(string reason, int code = -32602) : Exception(reason)
{
    internal int Code => code;
}

internal static class Wire
{
    internal const int FrameLimit = 8 * 1024 * 1024;
    internal const string Protocol = "hermes-gateway-v1";
    internal const string Prefix = "hermes-gateway-ticket.";
    internal static readonly JsonSerializerOptions Json = new() { AllowDuplicateProperties = false };
    internal static string Id() => Guid.NewGuid().ToString("N");
    internal static string Digest(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    internal static double Seconds(DateTimeOffset value) => value.ToUnixTimeMilliseconds() / 1000d;

    internal static JsonElement Get(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) ? item : default;

    internal static string? Text(this JsonElement value, string key, int limit = 256) => value.Get(key) switch
    {
        { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
        { ValueKind: JsonValueKind.String } text when text.GetString()!.Length <= limit => text.GetString(),
        _ => throw new RpcFault("invalid_params")
    };

    internal static string Require(this JsonElement value, string key, int limit = 256) =>
        value.Text(key, limit) is { } text && !string.IsNullOrWhiteSpace(text) ? text : throw new RpcFault("invalid_params");

    internal static long Number(this JsonElement value, string key, long? fallback = null) =>
        value.Get(key) switch
        {
            { ValueKind: JsonValueKind.Undefined } when fallback.HasValue => fallback.Value,
            { ValueKind: JsonValueKind.Number } number when number.TryGetInt64(out var n) && n >= 0 => n,
            _ => throw new RpcFault("invalid_params")
        };

    internal static bool Flag(this JsonElement value, string key, bool? fallback = null) =>
        value.Get(key) switch
        {
            { ValueKind: JsonValueKind.Undefined } when fallback.HasValue => fallback.Value,
            { ValueKind: JsonValueKind.True } => true,
            { ValueKind: JsonValueKind.False } => false,
            _ => throw new RpcFault("invalid_params")
        };

    internal static void Allow(this JsonElement value, params string[] keys)
    {
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any(p => !keys.Contains(p.Name)))
            throw new RpcFault("invalid_params");
    }
}
