using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hermes.Core;

namespace Hermes.Tools;

/// <summary>One turn's already authorized definitions. The bridge has no registry, credentials or independent tools.</summary>
public sealed partial class ToolBridge
{
    private const int MaxTools = 256;
    private const int MaxReplyBytes = 256 * 1024;
    private static readonly JsonDocumentOptions Json = new() { AllowDuplicateProperties = false, MaxDepth = 32 };
    private static readonly HashSet<string> Defaults = new(StringComparer.Ordinal)
    {
        "computer_use", "session_search", "image_generate", "todo_list", "process_manage", "cronjob_manage",
        "browser_vault", "text_to_speech", "drive_preview", "gui_tour", "desktop_preview", "annotate_preview",
        "manage_catalog", "show_tip", "desktop_project", "close_terminal", "set_theme", "read_terminal",
        "read_window_below", "focus_pane"
    };

    private readonly Dictionary<string, Entry> _deferred = new(StringComparer.Ordinal);
    private readonly HashSet<string> _direct = new(StringComparer.Ordinal);

    /// <summary>The unabridged grant set for internal dispatch checks, without the bridge itself.</summary>
    public IReadOnlyList<ToolDefinition> Available { get; }

    /// <summary>The model-facing definitions. Only deferred names can be called through tool_call.</summary>
    public IReadOnlyList<ToolDefinition> Definitions { get; }
    public int DeferredCount => _deferred.Count;

    public ToolBridge(IEnumerable<ToolDefinition> available, int contextLength = 128000, IEnumerable<string>? deferTools = null)
    {
        var requested = deferTools?.Take(MaxTools + 1).ToArray();
        var selected = requested?.ToHashSet(StringComparer.Ordinal);
        var granted = available.Take(MaxTools + 1).ToArray();
        if (granted.Length > MaxTools || requested?.Length > MaxTools)
            throw new ArgumentException("Limit a turn to 256 tool definitions and 256 deferred names.");
        var visible = new List<ToolDefinition>();
        var underlying = new List<ToolDefinition>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in granted)
        {
            if (HasTool(tool.Name)) continue;
            if (!ToolCallEnvelope.IsBridgeTarget(tool.Name) || !names.Add(tool.Name))
                throw new ArgumentException("Use unique, valid tool names for this turn.");
            underlying.Add(tool);
            var defer = selected?.Contains(tool.Name) ??
                (Defaults.Contains(tool.Name) || tool.Name.StartsWith("mcp__", StringComparison.Ordinal));
            if (defer)
                _deferred.Add(tool.Name, new Entry(tool));
            else
            {
                visible.Add(tool);
                _direct.Add(tool.Name);
            }
        }
        Available = underlying.AsReadOnly();
        if (_deferred.Count > 0) visible.AddRange(BridgeDefinitions(contextLength));
        Definitions = visible.AsReadOnly();
    }

    public static bool HasTool(string name) => name is "tool_search" or "tool_describe" or "tool_call";

    private IEnumerable<ToolDefinition> BridgeDefinitions(int contextLength)
    {
        var description = $"Search {DeferredCount} additional tools by capability or exact name. " +
            "Use tool_describe for parameters, then tool_call for one invocation. Call already loaded tools directly. Normal approvals still apply.";
        var budget = Math.Clamp(contextLength / 5, 0, 16_000);
        var listed = _deferred.Values.Where(entry => entry.Schema != null).OrderBy(entry => entry.Name, StringComparer.Ordinal).ToArray();
        var listing = string.Join('\n', listed.Select(entry => $"- {entry.Name}: {entry.Listing}"));
        if (listing.Length > budget) listing = string.Join(", ", listed.Select(entry => entry.Name));
        if (listing.Length > 0 && listing.Length <= budget) description += "\n\nAvailable on demand\n" + listing;

        yield return new("tool_search", description, """
            {"type":"object","properties":{
              "queries":{"type":"array","items":{"type":"string","maxLength":256},"minItems":1,"maxItems":7,"description":"One keyword query per capability."},
              "limit":{"type":"integer","minimum":1,"maximum":25,"description":"Maximum matches per query. Defaults to 5."}
            },"required":["queries"],"additionalProperties":false}
            """);
        yield return new("tool_describe", "Load schemas for up to ten exact names returned by tool_search.", """
            {"type":"object","properties":{
              "names":{"type":"array","items":{"type":"string","maxLength":128},"minItems":1,"maxItems":10}
            },"required":["names"],"additionalProperties":false}
            """);
        yield return new("tool_call", "Invoke one deferred tool with arguments matching tool_describe. Normal approvals still apply.", """
            {"type":"object","properties":{"calls":{"type":"array","minItems":1,"maxItems":1,
              "items":{"type":"object","properties":{"name":{"type":"string"},"arguments":{"type":"object"}},
              "required":["name","arguments"],"additionalProperties":false}
            }},"required":["calls"],"additionalProperties":false}
            """);
    }

    public async Task<ToolResult> ExecuteAsync(ToolCall call, Func<ToolCall, CancellationToken, Task<ToolResult>> dispatch,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (DeferredCount == 0 || !HasTool(call.Name)) return ToolJson.Error("Tool unavailable in this turn.");
        ToolCall inner;
        try
        {
            if (call.Name != "tool_call")
            {
                if (string.IsNullOrWhiteSpace(call.Arguments) || call.Arguments.Length > 32_768)
                    return ToolJson.Error("Supply a bounded JSON object.");
                using var document = JsonDocument.Parse(call.Arguments, Json);
                var args = document.RootElement;
                if (args.ValueKind != JsonValueKind.Object)
                    return ToolJson.Error("Supply a JSON object.");
                if (call.Name == "tool_search")
                {
                    if (args.EnumerateObject().Any(p => p.Name is not ("queries" or "limit")))
                        return ToolJson.Error("Supply queries and an optional result limit.");
                    var queries = Strings(args, "queries", 7, 256);
                    return Search(queries, args.Number("limit", 5, 1, 25), token);
                }
                if (args.EnumerateObject().Any(p => p.Name != "names"))
                    return ToolJson.Error("Supply an array of exact tool names.");
                return Describe(Strings(args, "names", 10, 128).Distinct(StringComparer.Ordinal));
            }

            if (!ToolCallEnvelope.TryUnwrap(call, out inner))
                return ToolJson.Error("Supply one call with an exact name and an arguments object. Nested bridge calls are unavailable.");
            if (!_deferred.TryGetValue(inner.Name, out var entry))
                return ToolJson.Error(_direct.Contains(inner.Name)
                    ? "This tool is already loaded. Call it directly." : "Tool unavailable in this turn.");
            if (entry.Schema == null)
                return ToolJson.Error("This tool has an unsupported or unsafe schema. It was not invoked.");
            var arguments = JsonElement.Parse(inner.Arguments, Json);
            if (entry.Schema.Validate(arguments, token) is { } problem)
                return Reply(new
                {
                    error = "Arguments do not match the deferred tool schema. The tool was not invoked.",
                    problem.Path, problem.Constraint, parameters = entry.Schema.Root,
                    hint = "Use arguments matching these parameters."
                }, true);
        }
        catch (ArgumentException ex) { return ToolJson.Error(ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or RegexMatchTimeoutException)
        {
            return ToolJson.Error("Invalid tool request. Use the documented JSON shape with unique keys.");
        }

        // Dispatch only once and preserve the original approval, id, result, error state and attachments.
        token.ThrowIfCancellationRequested();
        return await dispatch(inner, token).ConfigureAwait(false);
    }

    private static string[] Strings(JsonElement args, string name, int maximum, int length)
    {
        if (!args.TryGetProperty(name, out var raw) || raw.ValueKind is not (JsonValueKind.String or JsonValueKind.Array) ||
            raw.ValueKind == JsonValueKind.Array && raw.GetArrayLength() > maximum)
            throw new ArgumentException($"Supply 1–{maximum} strings in {name}.");
        var values = raw.ValueKind == JsonValueKind.String ? [raw] : raw.EnumerateArray().ToArray();
        var result = new List<string>();
        foreach (var value in values)
        {
            if (value.ValueKind != JsonValueKind.String)
                throw new ArgumentException($"Supply strings in {name}.");
            var text = value.GetString()!.Trim();
            if (text.Length > length || text.Any(FileAccessPolicy.UnsafeControl))
                throw new ArgumentException($"Use visible {name} up to {length} characters each.");
            if (text.Length > 0) result.Add(text);
        }
        if (result.Count == 0) throw new ArgumentException($"Supply at least one non-empty string in {name}.");
        return result.ToArray();
    }

    private ToolResult Describe(IEnumerable<string> names)
    {
        var tools = new Dictionary<string, object>(StringComparer.Ordinal);
        var missing = new List<string>();
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (_direct.Contains(name)) errors[name] = "Already loaded. Call this tool directly.";
            else if (!_deferred.TryGetValue(name, out var entry)) missing.Add(name);
            else if (entry.Schema == null) errors[name] = "This tool has an unsupported or unsafe schema.";
            else tools.Add(name, new { entry.Description, parameters = entry.Schema.Root });
        }
        return Reply(new
        {
            tools, not_found = missing.Count == 0 ? null : missing, errors = errors.Count == 0 ? null : errors,
            hint = missing.Count == 0 ? null : "Use tool_search to check available names."
        });
    }

    private static ToolResult Reply(object value, bool error = false)
    {
        var result = ToolJson.Result(value, error);
        return Encoding.UTF8.GetByteCount(result.Content) <= MaxReplyBytes ? result :
            ToolJson.Error("Catalog output exceeds 256 KiB. Request fewer tools or a smaller limit.");
    }

    private static string Clip(string text, int limit) => text.Length <= limit ? text :
        text[..(char.IsHighSurrogate(text[limit - 2]) ? limit - 2 : limit - 1)] + "…";
}
