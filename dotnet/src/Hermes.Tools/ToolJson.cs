using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Core;

namespace Hermes.Tools;

internal static class ToolJson
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static ToolResult Result(object result, bool error = false) =>
        new(JsonSerializer.Serialize(result, Options), error);

    internal static ToolResult Error(string message) => Result(new { success = false, error = message }, true);

    internal static string Require(this JsonElement args, string name, bool allowEmpty = false)
    {
        var value = args.Text(name);
        if (value is null || (!allowEmpty && string.IsNullOrWhiteSpace(value)))
            throw new ArgumentException($"'{name}' is required.");
        return value;
    }

    internal static string? Text(this JsonElement args, string name)
    {
        if (!args.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() :
            throw new ArgumentException($"'{name}' must be a string.");
    }

    internal static bool Flag(this JsonElement args, string name)
    {
        if (!args.TryGetProperty(name, out var value))
            return false;
        return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() :
            throw new ArgumentException($"'{name}' must be a boolean.");
    }

    internal static int Number(this JsonElement args, string name, int fallback, int min, int max)
    {
        if (!args.TryGetProperty(name, out var value))
            return fallback;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= min && number <= max)
            return number;
        throw new ArgumentException($"'{name}' must be an integer between {min} and {max}.");
    }

    internal static JsonElement[] Operations(this JsonElement args)
    {
        if (!args.TryGetProperty("operations", out var array))
            return [args];
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() is < 1 or > 100)
            throw new ArgumentException("Supply a list of 1–100 operations.");
        var operations = array.EnumerateArray().ToArray();
        if (operations.Any(item => item.ValueKind != JsonValueKind.Object))
            throw new ArgumentException("Each operation must be an object.");
        return operations;
    }

    internal static async Task ConfirmAsync(ApprovalHandler? handler, ApprovalRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (handler is null || !await handler(request, token).ConfigureAwait(false))
            throw new UnauthorizedAccessException("The user did not approve this action. Nothing was changed.");
        token.ThrowIfCancellationRequested();
    }
}
