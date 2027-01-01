using System.Text.Json;

namespace Hermes.Gateway;

public sealed record GatewayTodo(string Id, string Content, string Status, string? Parent);

public sealed partial class GatewayClient
{
    /// <summary>Latest plan from the session's snapshot and live events. Does not remount the session.</summary>
    public GatewayTodoState? CurrentPlan(string sessionId) => Volatile.Read(ref Session(sessionId).TodoState);
}

/// <summary>Full plan for a session. An empty list at a positive revision explicitly clears the plan.</summary>
public sealed record GatewayTodoState(IReadOnlyList<GatewayTodo> Todos, long Revision)
{
    internal static GatewayTodoState? Parse(JsonElement data)
    {
        var rows = data.Get("todos");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 256 ||
            data.Long("revision") is not (>= 0 and { } revision) || revision == 0 && rows.GetArrayLength() == 0)
            return null;

        // A bad optional plan must not prevent the user from opening their conversation.
        var tasks = new List<GatewayTodo>();
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            foreach (var row in rows.EnumerateArray())
            {
                string? id = row.String("id"), content = row.String("content"), status = row.String("status");
                if (string.IsNullOrWhiteSpace(id) || id.Length > 512 || id.Any(char.IsControl) ||
                    !indices.TryAdd(id, tasks.Count) || string.IsNullOrWhiteSpace(content) || content.Length > 8000 ||
                    status is not ("pending" or "in_progress" or "completed" or "cancelled"))
                    return null;
                tasks.Add(new GatewayTodo(id, content, status, row.String("parent")));
            }
        }
        catch (InvalidOperationException) { return null; }

        // Keep tasks visible even if a truncated plan lost a parent or a peer sent a cycle.
        for (int index = 0; index < tasks.Count; index++)
        {
            var seen = new HashSet<int> { index };
            int current = index;
            while (tasks[current].Parent is { } parent)
            {
                if (!indices.TryGetValue(parent, out int next) || !seen.Add(next))
                {
                    tasks[current] = tasks[current] with { Parent = null };
                    break;
                }
                current = next;
            }
        }
        return new GatewayTodoState(tasks.AsReadOnly(), revision);
    }
}
