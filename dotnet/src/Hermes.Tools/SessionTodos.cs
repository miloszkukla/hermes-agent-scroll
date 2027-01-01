using System.Text.Json;
using Hermes.Core;
using Item = Hermes.Tools.PlanEntry;

namespace Hermes.Tools;

public sealed record PlanEntry(string Id, string Content, string Status, string? Parent);

internal sealed class SessionTodos
{
    private readonly Lock _sync = new();
    private List<Item> _items = [];
    private int _revision;

    internal IReadOnlyList<Item> Snapshot()
    {
        lock (_sync) return _items.ToArray();
    }

    internal ToolResult Execute(JsonElement args)
    {
        lock (_sync)
        {
            var omitted = 0;
            if (args.TryGetProperty("todos", out var todos))
            {
                if (todos.ValueKind != JsonValueKind.Array)
                    throw new ArgumentException("'todos' must be a list.");
                var result = Update(todos, args.Flag("merge"));
                omitted = Math.Max(0, result.Count - 256);
                if (omitted > 0)
                    result.RemoveRange(256, omitted);
                ResolveParents(result);
                if (!result.SequenceEqual(_items))
                {
                    _revision++;
                    _items = result;
                }
            }

            return ToolJson.Result(new
            {
                not_saved = omitted == 0 ? null : new { count = omitted, note = "Only the first 256 tasks were kept." },
                todos = _items,
                revision = _revision,
                summary = new
                {
                    total = _items.Count,
                    pending = _items.Count(i => i.Status == "pending"),
                    in_progress = _items.Count(i => i.Status == "in_progress"),
                    completed = _items.Count(i => i.Status == "completed"),
                    cancelled = _items.Count(i => i.Status == "cancelled")
                }
            });
        }
    }

    private List<Item> Update(JsonElement array, bool merge)
    {
        var result = merge ? new List<Item>(_items) : [];
        var indices = result.Select((item, index) => (item.Id, index)).ToDictionary(x => x.Id, x => x.index);
        var recent = array.EnumerateArray().Reverse().DistinctBy(item => item.Require("id").Trim()).Reverse();
        foreach (var value in recent)
        {
            var id = value.Require("id").Trim();
            if (id.Length > 255)
                throw new ArgumentException("Task IDs are limited to 255 characters.");
            var exists = indices.TryGetValue(id, out var index);
            var prior = exists ? result[index] : null;
            var content = (value.Text("content") ?? prior?.Content)?.Trim();
            if (string.IsNullOrEmpty(content))
                throw new ArgumentException($"Task '{id}' needs a description.");
            if (content.Length > 4000)
                content = content[..3987] + "… [truncated]";
            var status = Normalize(value.Text("status") ?? prior?.Status ?? "pending");
            var parent = value.TryGetProperty("parent", out _) ? value.Text("parent")?.Trim() : prior?.Parent;
            var item = new Item(id, content, status, string.IsNullOrEmpty(parent) ? null : parent);
            if (exists)
                result[index] = item;
            else
                result.Add(item);
        }

        if (result.All(item => item.Parent == null))
        {
            var firstPending = result.FindIndex(item => item.Status == "pending");
            var firstActive = result.FindIndex(item => item.Status == "in_progress");
            if (firstPending >= 0 && firstActive > firstPending)
            {
                var current = result[firstActive];
                result.RemoveAt(firstActive);
                result.Insert(firstPending, current);
            }
        }
        return result;
    }

    private static void ResolveParents(List<Item> items)
    {
        var indices = items.Select((item, index) => (item.Id, index)).ToDictionary(x => x.Id, x => x.index);
        for (var index = 0; index < items.Count; index++)
        {
            var seen = new HashSet<int> { index };
            var current = index;
            while (items[current].Parent is { } parent)
            {
                if (!indices.TryGetValue(parent, out var next))
                {
                    items[current] = items[current] with { Parent = null };
                    break;
                }
                if (!seen.Add(next))
                {
                    items[next] = items[next] with { Parent = null };
                    break;
                }
                current = next;
            }
        }
    }

    private static string Normalize(string status) => status.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_') switch
    {
        "in_progress" or "inprogress" or "active" or "doing" => "in_progress",
        "completed" or "done" or "complete" or "finished" => "completed",
        "cancelled" or "canceled" or "skipped" => "cancelled",
        "pending" or "todo" or "to_do" or "open" => "pending",
        _ => throw new ArgumentException("Unknown task status.")
    };
}
