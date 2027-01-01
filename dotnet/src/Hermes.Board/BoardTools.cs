using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Context;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Board;

/// <summary>Model access to a local profile board. Both reads and writes require an interactive decision.</summary>
public static class BoardTools
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private static readonly JsonSerializerOptions Preview = new() { WriteIndented = true };
    private static readonly object Text = new { type = "string" };
    private static readonly object Flag = new { type = "boolean" };
    private static object Choices(params string[] values) => new { type = "string", @enum = values };
    private static ToolDefinition Define(string name, string description, object properties, params string[] required) =>
        new(name, description, JsonSerializer.Serialize(new { type = "object", properties, required, additionalProperties = false }));

    public static IReadOnlyList<ToolDefinition> Definitions { get; } = Array.AsReadOnly<ToolDefinition>(
    [
        Define("kanban_list", "List local board tasks by status, assignee or tenant. Requires approval.",
            new
            {
                status = Choices([.. BoardStore.Statuses]), assignee = Text, tenant = Text, include_archived = Flag,
                limit = new { type = "integer", minimum = 1, maximum = 200 }, offset = new { type = "integer", minimum = 0 }
            }),
        Define("kanban_show", "Read a task, parent results, comments and recent events with approval.",
            new { task_id = Text }, "task_id"),
        Define("kanban_create", "Create a local task. Open parents keep it in todo. Assignment records ownership and never launches a worker.",
            new
            {
                title = Text, body = Text, assignee = Text, priority = new { type = "integer" },
                parents = new { type = "array", items = Text, maxItems = 128 }, tenant = Text,
                triage = Flag, idempotency_key = Text
            }, "title"),
        Define("kanban_assign", "Assign a local task to a profile label. An empty assignee clears ownership.",
            new { task_id = Text, assignee = Text }, "task_id", "assignee"),
        Define("kanban_comment", "Append a durable comment to one task.",
            new { task_id = Text, body = Text }, "task_id", "body"),
        Define("kanban_link", "Add a parent dependency. An unfinished parent holds a ready child in todo.",
            new { parent_id = Text, child_id = Text }, "parent_id", "child_id"),
        Define("kanban_unlink", "Remove a dependency and check whether the child is ready.",
            new { parent_id = Text, child_id = Text }, "parent_id", "child_id"),
        Define("kanban_transition", "Move a task to triage, requeue or reopen it with ready, start it, or archive it.",
            new { task_id = Text, status = Choices("triage", "ready", "running", "archived"), reason = Text }, "task_id", "status"),
        Define("kanban_complete", "Mark a task done. Include a summary or result as a handoff for dependent tasks.",
            new { task_id = Text, summary = Text, result = Text }, "task_id"),
        Define("kanban_block", "Record why a task cannot proceed. Dependency blocks wait for open parents.",
            new { task_id = Text, reason = Text, kind = Choices("dependency", "needs_input", "capability", "transient") },
            "task_id", "reason"),
        Define("kanban_unblock", "Resume a blocked task, subject to outstanding dependencies.",
            new { task_id = Text }, "task_id"),
        Define("kanban_request_review", "Send finished work for review with a summary and optional reviewer.",
            new { task_id = Text, summary = Text, reviewer = Text }, "task_id", "summary"),
        Define("kanban_request_changes", "Return a task in review to its implementer with requested changes.",
            new { task_id = Text, reason = Text }, "task_id", "reason")
    ]);

    public static bool HasTool(string name) => Definitions.Any(d => d.Name == name);

    private static ToolResult Error(string message) =>
        new(JsonSerializer.Serialize(new { success = false, error = message }), true);

    public static async Task<ToolResult> ExecuteAsync(BoardStore store, ToolCall call, ApprovalHandler? approve,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var definition = Definitions.FirstOrDefault(d => d.Name == call.Name);
        if (definition == null || approve == null)
            return Error("Board access requires an enabled tool and interactive approval.");
        if (string.IsNullOrWhiteSpace(call.Arguments) || call.Arguments.Length > 65_536)
            return Error("Provide one JSON object with up to 65,536 characters.");
        try
        {
            using var document = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            var args = document.RootElement;
            Validate(definition, args);
            var read = call.Name is "kanban_list" or "kanban_show";
            var target = read ? store : await Task.Run(store.Snapshot, cancellationToken).ConfigureAwait(false);
            var action = read ? "Share local board data with the model" : "Change the local task board";
            var request = new ApprovalRequest(call.Name, action,
                $"{call.Name}\n{store.DatabasePath}\n\n{JsonSerializer.Serialize(args, Preview)}");
            if (!await approve(request, cancellationToken).ConfigureAwait(false))
                return Error("The user declined board access. Do not retry.");
            cancellationToken.ThrowIfCancellationRequested();
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = Dispatch(target, call.Name, args);
                return new ToolResult(JsonSerializer.Serialize(result, Json));
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return Error("Use valid JSON with unique keys.");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            return Error(SecretRedactor.Redact(ex.Message));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SqliteException)
        {
            return Error("Could not access the local board. Check profile permissions and database format.");
        }
    }

    private static void Validate(ToolDefinition definition, JsonElement args)
    {
        using var schema = JsonDocument.Parse(definition.ParametersJson);
        var properties = schema.RootElement.GetProperty("properties");
        if (args.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Task arguments must be an object.");
        foreach (var key in schema.RootElement.GetProperty("required").EnumerateArray())
            if (!args.TryGetProperty(key.GetString()!, out _))
                throw new ArgumentException($"Missing {key.GetString()}.");
        foreach (var field in args.EnumerateObject())
        {
            if (!properties.TryGetProperty(field.Name, out var property))
                throw new ArgumentException("Unknown board argument.");
            var value = field.Value;
            var valid = property.GetProperty("type").GetString() switch
            {
                "string" => value.ValueKind == JsonValueKind.String &&
                    (field.Name == "assignee" || !string.IsNullOrWhiteSpace(value.GetString())) &&
                    (!property.TryGetProperty("enum", out var choices) || choices.EnumerateArray().Any(a => a.GetString() == value.GetString())),
                "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) &&
                    (!property.TryGetProperty("minimum", out var min) || number >= min.GetInt32()) &&
                    (!property.TryGetProperty("maximum", out var max) || number <= max.GetInt32()),
                "boolean" => value.ValueKind is JsonValueKind.False or JsonValueKind.True,
                "array" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= 128 &&
                    value.EnumerateArray().All(p => p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString())),
                _ => false
            };
            if (!valid)
                throw new ArgumentException($"Invalid value for {field.Name}.");
        }
        if (definition.Name == "kanban_complete" && !args.TryGetProperty("summary", out _) && !args.TryGetProperty("result", out _))
            throw new ArgumentException("Completion requires a summary or result.");
    }

    private static object Dispatch(BoardStore store, string name, JsonElement args)
    {
        string? Value(string key) => args.TryGetProperty(key, out var value) ? value.GetString() : null;
        bool Boolean(string key) => args.TryGetProperty(key, out var value) && value.GetBoolean();
        int Number(string key, int fallback = 0) => args.TryGetProperty(key, out var value) ? value.GetInt32() : fallback;
        var id = Value("task_id")!;
        if (name == "kanban_list")
        {
            var limit = Number("limit", 50);
            var offset = Number("offset");
            var list = store.Page(Value("status"), Value("assignee"), Value("tenant"), Boolean("include_archived"), limit, offset);
            var truncated = list.Count > limit;
            return new
            {
                success = true, count = Math.Min(limit, list.Count), tasks = list.Take(limit).Select(Summary),
                limit, truncated, next_offset = truncated ? (long?)offset + limit : null
            };
        }
        if (name == "kanban_show")
        {
            var detail = store.Details(id);
            return new
            {
                success = true,
                task = detail.Task with
                {
                    Title = Safe(detail.Task.Title)!, Body = Safe(detail.Task.Body), Assignee = Safe(detail.Task.Assignee),
                    Tenant = Safe(detail.Task.Tenant), Result = Safe(detail.Task.Result)
                },
                parents = detail.Parents.Take(50).Select(t => t.Id),
                unsatisfied_parents = detail.Parents.Where(t => t.Status is not ("done" or "archived")).Take(50).Select(t => new { t.Id, t.Status }),
                parent_handoffs = detail.Parents.Take(50).Select(t => new { t.Id, title = Safe(t.Title), t.Status, result = Safe(t.Result, 1000) }),
                children = detail.Children.Take(50).Select(t => t.Id),
                comments = detail.Comments.TakeLast(10).Select(c => new { c.Id, author = Safe(c.Author), body = Safe(c.Body, 2000), c.CreatedAt }),
                events = detail.Events.TakeLast(20).Select(e => new { e.Kind, e.FromStatus, e.ToStatus, detail = Safe(e.Detail, 500), e.CreatedAt }),
                truncated = detail.Comments.Count > 10 || detail.Events.Count > 20 || detail.Parents.Count > 50 || detail.Children.Count > 50
            };
        }
        if (name == "kanban_comment")
        {
            var comment = store.Comment(id, Value("body")!, "assistant");
            return new { success = true, task_id = id, comment_id = comment.Id };
        }
        var task = name switch
        {
            "kanban_create" => store.Create(Value("title")!, Value("body"), Value("assignee"), Number("priority"),
                args.TryGetProperty("parents", out var parents) ? parents.EnumerateArray().Select(p => p.GetString()!).ToArray() : null,
                Value("tenant"), Boolean("triage"), Value("idempotency_key")),
            "kanban_assign" => store.Assign(id, Value("assignee")),
            "kanban_link" => store.Link(Value("parent_id")!, Value("child_id")!),
            "kanban_unlink" => store.Unlink(Value("parent_id")!, Value("child_id")!),
            "kanban_transition" => store.Transition(id, Value("status")!, Value("reason")),
            "kanban_complete" => store.Transition(id, "done", Value("summary") ?? Value("result")),
            "kanban_block" => store.Block(id, Value("reason")!, Value("kind")),
            "kanban_unblock" => store.Unblock(id),
            "kanban_request_review" => store.RequestReview(id, Value("summary")!, Value("reviewer")),
            "kanban_request_changes" => store.RequestChanges(id, Value("reason")!),
            _ => throw new ArgumentException("Unknown board tool.")
        };
        return new { success = true, task_id = task.Id, task.Status, gated = task.Status == "todo" };
    }

    private static string? Safe(string? value, int limit = 32_000)
    {
        if (value == null) return null;
        var text = SecretRedactor.Redact(value);
        return text.Length <= limit ? text : text[..limit] + "…";
    }

    private static object Summary(BoardRow row) => new
    {
        row.Task.Id, title = Safe(row.Task.Title), row.Task.Status, row.Task.Priority, assignee = Safe(row.Task.Assignee),
        tenant = Safe(row.Task.Tenant), row.Task.CreatedAt, row.Task.UpdatedAt, row.Task.StartedAt, row.Task.CompletedAt,
        parents = row.Parents.Take(50), children = row.Children.Take(50), parent_count = row.Parents.Count, child_count = row.Children.Count
    };
}
