using System.Text;
using System.Text.Json;

namespace Hermes.Gateway;

internal static class SubagentWire
{
    internal static InvalidDataException Invalid() => new("Invalid gateway subagent response.");

    internal static bool ValidId(string? value) =>
        value is { Length: > 0 and <= 256 } && !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));

    internal static string? OptionalId(JsonElement row, string name)
    {
        if (row.Get(name).ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        var id = row.String(name);
        return ValidId(id) ? id : throw Invalid();
    }

    internal static string Id(JsonElement row, string name) => OptionalId(row, name) ?? throw Invalid();

    internal static string? Text(JsonElement row, string name, int maximum = 65536)
    {
        if (row.Get(name).ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        var value = row.String(name);
        return value != null && value.Length <= maximum ? value : throw Invalid();
    }

    internal static int? Number(JsonElement row, string name)
    {
        if (row.Get(name).ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        return row.Long(name) is >= 0 and <= int.MaxValue and { } value ? (int)value : throw Invalid();
    }

    internal static DateTimeOffset? Time(JsonElement row, string name)
    {
        if (row.Get(name).ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        return row.Time(name) ?? throw Invalid();
    }

    internal static bool? OptionalFlag(JsonElement row, string name) => row.Get(name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => throw Invalid()
    };

    internal static void Unique(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object) throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in row.EnumerateObject())
            if (names.Count >= 128 || !names.Add(field.Name)) throw Invalid();
    }

    internal static void Check(JsonElement row, string session, string? profile, long generation, string? child = null)
    {
        Unique(row);
        if (row.Get("session_id").ValueKind != JsonValueKind.Undefined && row.String("session_id") != session ||
            row.Get("profile_id").ValueKind != JsonValueKind.Undefined && row.String("profile_id") != profile ||
            row.Get("execution_generation").ValueKind != JsonValueKind.Undefined && row.Long("execution_generation") != generation ||
            child != null && Id(row, "subagent_id") != child)
            throw Invalid();
    }

    static IEnumerable<JsonElement> Rows(JsonElement data, string key, int maximum)
    {
        var rows = data.Get(key);
        if (rows.ValueKind == JsonValueKind.Undefined && key != "subagents") yield break;
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > maximum) throw Invalid();
        foreach (var row in rows.EnumerateArray()) yield return row;
    }

    static string Status(JsonElement row) => Text(row, "status", 64) is { Length: > 0 } status ? status : throw Invalid();

    internal static GatewaySubagents List(JsonElement data, string session, string? profile, SubagentScope scope)
    {
        Check(data, session, profile, scope.Generation);
        var live = new List<GatewaySubagent>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Rows(data, "subagents", 1024))
        {
            Check(row, session, profile, scope.Generation);
            var child = new GatewaySubagent(session, scope, row);
            if (!ids.Add(child.SubagentId) || child.ParentId == child.SubagentId) throw Invalid();
            live.Add(child);
        }
        var failed = new List<GatewayFailedDelegation>();
        foreach (var row in Rows(data, "delegations", 512))
        {
            Unique(row);
            failed.Add(new(Id(row, "delegation_id"), Number(row, "task_index") ?? 0, Status(row),
                Text(row, "goal") ?? "", Text(row, "error"), Time(row, "dispatched_at"), Time(row, "completed_at")));
        }
        // A single persisted call can have several finished tasks. The (call, index) pair is
        // meaningful inside the durable ledger, never a substitute for a live subagent_id.
        var outcomes = new List<GatewayDelegationOutcome>();
        foreach (var row in Rows(data, "outcomes", 16384))
        {
            Unique(row);
            outcomes.Add(new(Id(row, "delegation_id"), Number(row, "task_index") ?? throw Invalid(), Status(row),
                OptionalId(row, "subagent_id"), OptionalId(row, "child_session_id")));
        }
        return new(session, live.AsReadOnly(), failed.AsReadOnly(), outcomes.AsReadOnly());
    }

    internal static GatewaySubagentTail Tail(JsonElement data, string child)
    {
        bool available = OptionalFlag(data, "available") ?? throw Invalid();
        bool truncated = OptionalFlag(data, "truncated") ?? throw Invalid();
        string text = Text(data, "text", 16384) ?? throw Invalid();
        if (!available && (truncated || text.Length != 0) || Encoding.UTF8.GetByteCount(text) > 16384) throw Invalid();
        return new(child, available, text, truncated);
    }

    internal static GatewaySubagentEvent? Event(string type, JsonElement frame, string? session, string? profile)
    {
        if (!ValidId(session) || type is not ("subagent.spawn_requested" or "subagent.start" or "subagent.progress" or
            "subagent.thinking" or "subagent.tool" or "subagent.complete")) return null;
        try
        {
            var row = frame.Get("payload");
            long? generation = frame.Long("execution_generation") ?? row.Long("execution_generation");
            if (generation < 0) return null;
            Check(frame, session!, profile, generation ?? -1);
            Check(row, session!, profile, generation ?? -1);
            var child = OptionalId(row, "subagent_id");
            var delegation = OptionalId(row, "delegation_id");
            if (child == null && delegation == null) return null;
            return new(type, child, OptionalId(row, "child_session_id"), delegation, OptionalId(row, "parent_id"),
                Text(row, "model", 1024), Text(row, "status", 64), Text(row, "goal"), Text(row, "tool_name", 1024),
                Text(row, "summary"), Number(row, "depth"), Number(row, "task_index"), Number(row, "task_count"),
                Number(row, "tool_count"));
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
        {
            // A malformed optional lifecycle notification must never take down the parent's stream.
            return null;
        }
    }
}
