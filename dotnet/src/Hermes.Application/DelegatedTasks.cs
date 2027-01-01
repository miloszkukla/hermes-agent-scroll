using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Application;

internal sealed record DelegatedTask(string Goal, string? Context, IReadOnlyList<string>? Tools = null);

internal static partial class DelegatedTasks
{
    private const int GoalBytes = 8 * 1024;
    private const int ContextBytes = 32 * 1024;
    private const int BatchBytes = 64 * 1024;
    private const int EncodedBytes = 512 * 1024;

    // Upstream also accepts duplicate goals and ordinary generics, HTML tags and brace expressions.
    private static readonly Regex Placeholder = new(
        @"\A(?:todo|task\s*\d+)\z|<[a-z][a-z0-9]*(?:[ _-][a-z0-9]+)+>|\{[a-z][a-z0-9]*(?:[ _-][a-z0-9]+)+\}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static ToolDefinition Definition(int limit)
    {
        ValidateLimit(limit);
        var goal = new { type = "string", minLength = 1, maxLength = GoalBytes };
        var context = new { type = "string", maxLength = ContextBytes };
        var tools = new
        {
            type = "array", uniqueItems = true, maxItems = AllowedTools.Length,
            items = new { type = "string", @enum = AllowedTools },
            description = "Optional narrower access. Omit for available read-only tools or send [] for no tools."
        };
        var task = new
        {
            type = "object", properties = new { goal, context, tools },
            required = new[] { "goal" }, additionalProperties = false
        };
        var schema = new
        {
            type = "object", additionalProperties = false,
            properties = new
            {
                tasks = new { type = "array", minItems = 1, maxItems = limit, items = task },
                goal, context, tools
            }
        };
        return new("delegate_task",
            $"Run up to {limit} independent read-only subagents in parallel and wait for their summaries. " +
            "Use tasks with self-contained goals and optional context, or a single goal and context. " +
            "Each child sees only its task and permitted workspace tools. Requires approval. " +
            "UTF-8 limits are 8 KiB per goal, 32 KiB per context and 64 KiB total.",
            JsonSerializer.Serialize(schema));
    }

    private static void ValidateLimit(int limit)
    {
        if (limit is < 1 or > 8)
            throw new ArgumentException("Delegation requires a profile limit between 1 and 8.");
    }

    internal static IReadOnlyList<DelegatedTask> Parse(JsonElement args, int limit, IReadOnlyList<string>? knownSecrets = null)
    {
        ValidateLimit(limit);
        try
        {
            ValidateFields(args, outer: true);
            var ceiling = RestrictedTools(args, null);
            args.TryGetProperty("tasks", out var tasks);
            if (tasks.ValueKind == JsonValueKind.String)
            {
                var encoded = tasks.GetString()!;
                if (Encoding.UTF8.GetByteCount(encoded) > EncodedBytes)
                    throw new ArgumentException("The encoded task list is too large.");
                tasks = JsonElement.Parse(encoded, new() { AllowDuplicateProperties = false, MaxDepth = 4 });
                if (tasks.ValueKind != JsonValueKind.Array)
                    throw new ArgumentException("An encoded task list must contain a JSON array.");
            }
            if (tasks.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Array))
                throw new ArgumentException("Supply tasks as an array of objects.");

            int total = 0;
            if (tasks.ValueKind != JsonValueKind.Array || tasks.GetArrayLength() == 0)
                return [ReadTask(args, ceiling)];
            if (tasks.GetArrayLength() > limit)
                throw new ArgumentException($"Use at most {limit} independent tasks.");
            if (args.TryGetProperty("goal", out _) || args.TryGetProperty("context", out _))
                throw new ArgumentException("Use either a single goal or a task list. Put each child's context inside its task.");
            var batch = new List<DelegatedTask>(tasks.GetArrayLength());
            foreach (var task in tasks.EnumerateArray())
            {
                ValidateFields(task, outer: false);
                batch.Add(ReadTask(task, RestrictedTools(task, ceiling)));
            }
            return batch.AsReadOnly();

            DelegatedTask ReadTask(JsonElement item, IReadOnlyList<string>? tools)
            {
                var goal = ReadText(item, "goal", GoalBytes)?.Trim();
                if (string.IsNullOrWhiteSpace(goal) || Placeholder.IsMatch(goal))
                    throw new ArgumentException("Each task needs a specific goal without unfilled template markers.");
                return new(goal, ReadText(item, "context", ContextBytes), tools);
            }

            string? ReadText(JsonElement item, string field, int maximum)
            {
                if (!item.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null)
                    return null;
                if (value.ValueKind != JsonValueKind.String)
                    throw new ArgumentException($"Each {field} must be a string.");
                var text = value.GetString()!;
                var bytes = Encoding.UTF8.GetByteCount(text);
                if (bytes > maximum || WorkspaceReferences.HasHiddenControls(text))
                    throw new ArgumentException($"Use plain text of at most {maximum} UTF-8 bytes for each {field}.");
                var clean = SecretRedactor.Redact(text, knownSecrets ?? []);
                var size = Math.Max(bytes, Encoding.UTF8.GetByteCount(clean));
                if (size > maximum || (total += size) > BatchBytes)
                    throw new ArgumentException("Shorten the task descriptions to fit the 64 KiB batch budget and field limits.");
                return clean;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new ArgumentException("Supply valid task objects with unique field names and plain text.");
        }
    }

    private static void ValidateFields(JsonElement item, bool outer)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Each task must be an object with a goal.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in item.EnumerateObject())
        {
            if (!seen.Add(property.Name))
                throw new ArgumentException("Use unique task field names.");
            if (property.Name is "goal" or "context" or "tools") continue;
            if (property.Name == "role" && property.Value.ValueKind == JsonValueKind.String && property.Value.ValueEquals("leaf"))
                continue;
            if (outer && (property.Name == "tasks" ||
                property.Name == "action" && property.Value.ValueKind == JsonValueKind.String && property.Value.ValueEquals("spawn") ||
                property.Name == "background" && property.Value.ValueKind == JsonValueKind.False))
                continue;
            throw new ArgumentException("Only joined read-only tasks are supported. Use goal, context and optional tools.");
        }
    }
}
