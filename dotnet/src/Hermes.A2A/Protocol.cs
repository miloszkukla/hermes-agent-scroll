using System.Text.Json;

namespace Hermes.A2A;

internal static class Protocol
{
    internal const string Working = "TASK_STATE_WORKING";
    internal const string Completed = "TASK_STATE_COMPLETED";
    internal const string InputRequired = "TASK_STATE_INPUT_REQUIRED";
    internal const string Failed = "TASK_STATE_FAILED";
    internal const string Canceled = "TASK_STATE_CANCELED";

    internal static string Id(string prefix) => prefix + "-" + Guid.NewGuid().ToString("N");

    internal static JsonElement Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var item) ? item : default;

    internal static IEnumerable<JsonElement> Array(JsonElement obj, string name) =>
        Field(obj, name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    internal static string? Optional(JsonElement obj, string name, int maximum)
    {
        var field = Field(obj, name);
        if (field.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (field.ValueKind != JsonValueKind.String || field.GetString() is not { } value || value.Length > maximum)
            throw new ArgumentException();
        return value;
    }

    internal static string Required(JsonElement obj, string name, int maximum)
    {
        var value = Optional(obj, name, maximum);
        return !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException();
    }

    internal static object Part(string text) => new { text, mediaType = "text/plain" };
    internal static object Message(string role, string text, string context, string id) =>
        new { role, parts = new[] { Part(text) }, messageId = id, contextId = context };

    internal static string Text(JsonElement message)
    {
        var parts = Array(message, "parts").Take(17).ToArray();
        if (parts.Length is < 1 or > 16) throw new ArgumentException();
        if (parts.Any(p => p.ValueKind != JsonValueKind.Object ||
            p.EnumerateObject().Any(f => f.Name is not ("text" or "mediaType" or "kind" or "metadata")) ||
            Optional(p, "mediaType", 64) is not (null or "text/plain" or "text/markdown") ||
            Optional(p, "kind", 16) is not (null or "text"))) throw new ArgumentException();
        var text = string.Join("\n", parts.Select(p => Required(p, "text", 16000)));
        return text.Length <= 16000 && !text.Contains('\0') ? text : throw new ArgumentException();
    }
}
