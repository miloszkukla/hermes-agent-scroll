using System.Text;
using System.Text.Json;

namespace Hermes.Core;

/// <summary>Structural parsing only. A matching name is never a grant to invoke a tool.</summary>
public static class ToolCallEnvelope
{
    private const int MaxBytes = 256 * 1024;
    private static readonly JsonDocumentOptions Json = new() { AllowDuplicateProperties = false, MaxDepth = 32 };

    public static bool IsBridgeTarget(string name) =>
        name is { Length: > 0 and <= 128 } and not ("tool_search" or "tool_describe" or "tool_call") &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    /// <summary>Accept exactly one local call. Retain the provider's id and reject ambiguous or recursive requests.</summary>
    public static bool TryUnwrap(ToolCall outer, out ToolCall inner)
    {
        inner = null!;
        if (outer.Name != "tool_call" || string.IsNullOrWhiteSpace(outer.Arguments) ||
            outer.Arguments.Length > MaxBytes || Encoding.UTF8.GetByteCount(outer.Arguments) > MaxBytes)
            return false;
        try
        {
            using var document = JsonDocument.Parse(outer.Arguments, Json);
            var entry = document.RootElement;
            if (entry.ValueKind != JsonValueKind.Object) return false;
            if (entry.TryGetProperty("calls", out var calls))
            {
                if (entry.EnumerateObject().Any(p => p.Name != "calls")) return false;
                if (calls.ValueKind == JsonValueKind.String) calls = JsonElement.Parse(calls.GetString()!, Json);
                if (calls.ValueKind == JsonValueKind.Array)
                {
                    if (calls.GetArrayLength() != 1) return false;
                    calls = calls[0];
                }
                entry = calls;
            }
            if (entry.ValueKind != JsonValueKind.Object ||
                entry.EnumerateObject().Any(p => p.Name is not ("name" or "arguments")) ||
                !entry.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                !IsBridgeTarget(name.GetString()!))
                return false;

            var arguments = "{}";
            if (entry.TryGetProperty("arguments", out var value) && value.ValueKind != JsonValueKind.Null)
            {
                if (value.ValueKind == JsonValueKind.String)
                {
                    var text = value.GetString()!.Trim();
                    value = JsonElement.Parse(text is "" or "null" ? "{}" : text, Json);
                }
                if (value.ValueKind != JsonValueKind.Object) return false;
                arguments = value.GetRawText();
                if (arguments.Contains("\\u", StringComparison.Ordinal)) CheckStrings(value);
            }
            inner = new ToolCall(outer.Id, name.GetString()!, arguments);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    // JsonDocument defers decoding escaped surrogate pairs until a string is read.
    // Validate untyped and additional properties too, before they reach a downstream handler.
    private static void CheckStrings(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var field in value.EnumerateObject())
            {
                _ = field.Name;
                CheckStrings(field.Value);
            }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) CheckStrings(item);
        else if (value.ValueKind == JsonValueKind.String)
            _ = value.GetString();
    }
}
