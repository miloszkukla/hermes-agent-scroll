using System.Text.Json;
using Hermes.Core;

namespace Hermes.Context;

/// <summary>A completed view of a main skill guide. This identifies a past read and grants no write permission.</summary>
internal sealed record SkillViewEvidence(string Requested, string? Name, string? Content, DateTimeOffset? Timestamp)
{
    internal static SkillViewEvidence? Read(IReadOnlyList<ChatMessage> history, int index, ToolCall call)
    {
        if (history[index] is not { Role: "assistant", IsError: false, ToolCalls: { Count: <= 64 } calls } ||
            call.Name != "skill_view" || string.IsNullOrWhiteSpace(call.Id) || call.Arguments.Length > 4_096 ||
            calls.Count(other => other.Id == call.Id) != 1)
            return null;
        ChatMessage? result = null;
        for (var next = index + 1; next < history.Count && history[next].Role == "tool"; next++)
        {
            if (history[next].ToolCallId != call.Id) continue;
            if (result != null) return null;
            result = history[next];
        }
        if (result is not { IsError: false, ToolName: "skill_view", Content.Length: <= 1_048_576 }) return null;
        try
        {
            var options = new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false };
            using var args = JsonDocument.Parse(call.Arguments, options);
            using var response = JsonDocument.Parse(result.Content, options);
            var item = response.RootElement;
            if (Text(args.RootElement, "file_path") is not (null or "" or "SKILL.md") ||
                Text(item, "path") is not ("" or "SKILL.md") ||
                !item.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True ||
                Text(args.RootElement, "name") is not { } name)
                return null;
            return new SkillViewEvidence(name, Text(item, "name"), Text(item, "content"), result.Timestamp);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return null;
        }

        static string? Text(JsonElement item, string key) =>
            item.TryGetProperty(key, out var value) ? value.GetString() : null;
    }
}
