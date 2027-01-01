using System.Text.Json;
using System.Text.Json.Nodes;
using Hermes.Context;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Application;

internal static partial class DelegatedTasks
{
    // Each child has its own WorkspaceTools instance. Its plan is private and never persisted.
    private static readonly string[] AllowedTools = ["read_file", "search_files", "todo_list"];

    private static IReadOnlyList<string>? RestrictedTools(JsonElement item, IReadOnlyList<string>? parent)
    {
        if (!item.TryGetProperty("tools", out var value)) return parent;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > AllowedTools.Length)
            throw new ArgumentException("Supply an array of read-only tools or [] for no tools.");
        var selected = new List<string>(value.GetArrayLength());
        foreach (var tool in value.EnumerateArray())
        {
            if (tool.ValueKind != JsonValueKind.String || tool.GetString() is not { } name ||
                !AllowedTools.Contains(name) || selected.Contains(name) || parent != null && !parent.Contains(name))
                throw new ArgumentException("Choose distinct permitted tools from read_file, search_files and todo_list.");
            selected.Add(name);
        }
        return selected.AsReadOnly();
    }

    internal static ToolDefinition[] ReadOnlyTools(Preferences settings, WorkspaceTools worker, DelegatedTask task) =>
        worker.Definitions.Where(d => AllowedTools.Contains(d.Name) && settings.Allows(d.Name) &&
            (task.Tools == null || task.Tools.Contains(d.Name))).ToArray();

    internal static async Task<ToolResult> ExecuteAsync(WorkspaceTools worker, IReadOnlyList<ToolDefinition> definitions,
        ToolCall call, CancellationToken token, IReadOnlyList<string>? knownSecrets = null)
    {
        token.ThrowIfCancellationRequested();
        if (!AllowedTools.Contains(call.Name) || !definitions.Any(d => d.Name == call.Name))
            return new("Tool unavailable to this read-only subagent.", true);
        var result = await worker.ExecuteAsync(call, token).ConfigureAwait(false);
        if (result.Attachments is { Count: > 0 })
            return new("Delegated tasks accept text results only.", true);
        if (knownSecrets is not { Count: > 0 }) return result;

        // Values can contain JSON escapes for punctuation in a key. Mask the decoded
        // text so escaping cannot bypass redaction or invalidate a file/search result.
        try
        {
            var json = JsonNode.Parse(result.Content, documentOptions: new() { AllowDuplicateProperties = false, MaxDepth = 16 });
            if (json is not JsonObject) return new("Invalid workspace tool result.", true);
            Redact(json);
            return result with { Content = json.ToJsonString() };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return new("Could not verify the workspace tool result.", true);
        }

        void Redact(JsonNode? node)
        {
            token.ThrowIfCancellationRequested();
            switch (node)
            {
                case JsonObject obj:
                    for (int i = 0; i < obj.Count; i++) Redact(obj.GetAt(i).Value);
                    break;
                case JsonArray array:
                    for (int i = 0; i < array.Count; i++) Redact(array[i]);
                    break;
                case JsonValue value when value.TryGetValue<string>(out var text):
                    value.ReplaceWith(SecretRedactor.Redact(text, knownSecrets));
                    break;
            }
        }
    }
}
