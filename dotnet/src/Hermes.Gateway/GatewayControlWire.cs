using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Hermes.Gateway;

/// <summary>Parse the owner's public card projection. Never project routes, gate output or arbitrary metadata.</summary>
internal static class GatewayControlWire
{
    internal const int TextLimit = 65536;
    internal const int SubgoalLimit = 256;
    internal const int SubgoalTextLimit = 8192;

    static InvalidDataException Invalid() => new("Invalid gateway session control response.");

    static void Fields(JsonElement row, params ReadOnlySpan<string> allowed)
    {
        if (row.ValueKind != JsonValueKind.Object) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in row.EnumerateObject())
            if (field.Name.Length > 64 || !allowed.Contains(field.Name) || !seen.Add(field.Name))
                throw Invalid();
    }

    internal static bool ValidText(string text, int limit) =>
        text.Length <= limit && !text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n'));

    static string ReadText(JsonElement value, int limit = TextLimit) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { } text && ValidText(text, limit)
            ? text : throw Invalid();

    static string Text(JsonElement row, string key) => ReadText(row.Get(key));

    static string? Optional(JsonElement row, string key) =>
        row.Get(key).ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : Text(row, key);

    static string? NullableText(JsonElement row, string key) =>
        row.Get(key).ValueKind == JsonValueKind.Null ? null : Text(row, key);

    static int Count(JsonElement row, string key) => row.Long(key) is >= 0 and <= int.MaxValue and { } number
        ? (int)number : throw Invalid();

    static double Number(JsonElement row, string key) =>
        row.Get(key) is { ValueKind: JsonValueKind.Number } field && field.TryGetDouble(out var value) &&
        value is >= 0 and < 253402300800 ? value : throw Invalid();

    static double? OptionalTime(JsonElement row, string key) =>
        row.Get(key).ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : Number(row, key);

    static bool Flag(JsonElement row, string key) => row.Get(key).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw Invalid()
    };

    static IReadOnlyList<T> Rows<T>(JsonElement row, string key, int limit, Func<JsonElement, T> parse)
    {
        var array = row.Get(key);
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > limit) throw Invalid();
        return Array.AsReadOnly(array.EnumerateArray().Select(parse).ToArray());
    }

    static GatewayGoalContract Contract(JsonElement row)
    {
        Fields(row, "outcome", "verification", "constraints", "boundaries", "stop_when");
        return new(Text(row, "outcome"), Text(row, "verification"), Text(row, "constraints"),
            Text(row, "boundaries"), Text(row, "stop_when"));
    }

    static GatewayGoalGate Gate(JsonElement row)
    {
        Fields(row, "command", "timeout_seconds", "max_retries", "attempts", "last_exit_code");
        var exit = row.Get("last_exit_code");
        int? code = exit.ValueKind == JsonValueKind.Null ? null :
            exit.ValueKind == JsonValueKind.Number && exit.TryGetInt32(out int value) ? value : throw Invalid();
        return new(ReadText(row.Get("command"), 8192), Count(row, "timeout_seconds"),
            Count(row, "max_retries"), Count(row, "attempts"), code);
    }

    static GatewayGoalWait? Wait(JsonElement row)
    {
        if (row.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        var type = Text(row, "type");
        var reason = Text(row, "reason");
        if (type == "until")
        {
            Fields(row, "type", "reason", "until_at");
            return new(type, reason, Number(row, "until_at"), null, null);
        }
        Fields(row, "type", "reason", "target");
        return type switch
        {
            "session" when ReadText(row.Get("target"), 256) is { Length: > 0 } id && !id.Any(char.IsControl) =>
                new(type, reason, null, id, null),
            "pid" when Count(row, "target") is > 0 and var pid => new(type, reason, null, null, pid),
            _ => throw Invalid()
        };
    }

    static GatewayGoal? Goal(JsonElement row)
    {
        if (row.ValueKind == JsonValueKind.Null) return null;
        Fields(row, "title", "status", "turns_used", "max_turns", "contract", "subgoals", "gates",
            "created_at", "updated_at", "paused_reason", "last_verdict", "last_reason", "wait_barrier");
        var status = Text(row, "status");
        var verdict = Optional(row, "last_verdict");
        if (status is not ("active" or "paused" or "done") ||
            verdict is not (null or "blocked" or "continue" or "done" or "skipped" or "wait"))
            throw Invalid();
        return new(Text(row, "title"), status, Count(row, "turns_used"), Count(row, "max_turns"),
            Contract(row.Get("contract")), Rows(row, "subgoals", SubgoalLimit, item => ReadText(item, SubgoalTextLimit)),
            Rows(row, "gates", 128, Gate), OptionalTime(row, "created_at"), OptionalTime(row, "updated_at"),
            Optional(row, "paused_reason"), verdict, Optional(row, "last_reason"), Wait(row.Get("wait_barrier")));
    }

    static GatewayLoop? Loop(JsonElement row)
    {
        if (row.ValueKind == JsonValueKind.Null) return null;
        Fields(row, "prompt", "status", "mode", "interval_seconds", "current_delay", "times", "until", "max_ticks",
            "ticks_fired", "created_at", "last_fired_at", "next_due_at", "awaiting_response", "deferred_by_goal",
            "paused_reason", "last_stop_reason");
        var status = Text(row, "status");
        var mode = Text(row, "mode");
        if (status is not ("active" or "paused" or "done") || mode is not ("interval" or "self_paced"))
            throw Invalid();
        return new(Text(row, "prompt"), status, mode, Number(row, "interval_seconds"), Number(row, "current_delay"),
            Count(row, "times"), Text(row, "until"), Count(row, "max_ticks"), Count(row, "ticks_fired"),
            Number(row, "created_at"), Number(row, "last_fired_at"), Number(row, "next_due_at"),
            Flag(row, "awaiting_response"), Flag(row, "deferred_by_goal"),
            Optional(row, "paused_reason"), Optional(row, "last_stop_reason"));
    }

    static GatewayHeartbeat? Heartbeat(JsonElement row)
    {
        if (row.ValueKind == JsonValueKind.Null) return null;
        Fields(row, "prompt", "status", "interval_seconds", "created_at", "last_fired_at", "fire_count");
        var status = Text(row, "status");
        if (status is not ("active" or "paused")) throw Invalid();
        return new(Text(row, "prompt"), status, Count(row, "interval_seconds"), Number(row, "created_at"),
            Number(row, "last_fired_at"), Count(row, "fire_count"));
    }

    static void Owner(JsonElement data, string sessionId, string? profileId)
    {
        if (data.Get("session_id").ValueKind != JsonValueKind.Undefined && data.String("session_id") != sessionId ||
            data.Get("profile_id").ValueKind != JsonValueKind.Undefined && data.String("profile_id") != profileId)
            throw Invalid();
    }

    internal static GatewayControlSnapshot Read(JsonElement data, string sessionId, string? profileId, bool action = false)
    {
        try
        {
            if (action) Fields(data, "control", "session_id", "profile_id", "dispatch", "goal_resume");
            else Fields(data, "control", "session_id", "profile_id");
            Owner(data, sessionId, profileId);
            var cards = data.Get("control");
            Fields(cards, "goal", "loop", "heartbeat", "revision", "updated_at");
            var revision = ReadText(cards.Get("revision"), 256);
            var result = new GatewayControlSnapshot(sessionId, revision, Number(cards, "updated_at"),
                Goal(cards.Get("goal")), Loop(cards.Get("loop")), Heartbeat(cards.Get("heartbeat")));
            if (result.IsEmpty != (revision.Length == 0) || revision.Any(c => c is < '!' or > '~'))
                throw Invalid();
            return result;
        }
        catch (InvalidOperationException) { throw Invalid(); }
    }

    internal static GatewayControlSnapshot? Event(JsonElement frame, string? sessionId, string? profileId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 256 || sessionId.Any(char.IsControl)) return null;
        try
        {
            Owner(frame, sessionId, profileId);
            return Read(frame.Get("payload"), sessionId, profileId);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException) { return null; }
    }

    internal static GatewayControlDispatch Dispatch(JsonElement data)
    {
        try
        {
            var dispatch = data.Get("dispatch");
            Fields(dispatch, "type", "output", "notice", "message", "display");
            var type = Text(dispatch, "type");
            var message = NullableText(dispatch, "message");
            var resume = Optional(data, "goal_resume");
            if (type is not ("send" or "exec") || type == "send" && string.IsNullOrWhiteSpace(message) ||
                resume != null && (type != "send" || resume.Length is 0 or > 2048 || resume.Any(char.IsControl)))
                throw Invalid();
            return new(type, NullableText(dispatch, "output"), NullableText(dispatch, "notice"), message,
                NullableText(dispatch, "display"), resume);
        }
        catch (InvalidOperationException) { throw Invalid(); }
    }

    // Main's refresh_resume treats a malformed token or digest mismatch as ordinary user text.
    // Verify the exact generated message (no file prefix) before enabling a model submission.
    internal static bool VerifiedResume(GatewayGoal previous, GatewayControlResult result)
    {
        if (result.Control.Goal is not { Status: "active", CreatedAt: { } created, WaitBarrier: null } goal ||
            previous.CreatedAt != created || previous.Title != goal.Title ||
            result.Dispatch is not { Type: "send", Display: "/goal resume", Message: { } prompt,
                GoalResume: { Length: > 0 and <= 128 } token })
            return false;

        static double? Stamp(string value) =>
            value.Length > 0 && char.IsAsciiDigit(value[0]) && char.IsAsciiDigit(value[^1]) &&
            double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var stamp) &&
            stamp is >= 0 and < 253402300800 ? stamp : null;

        var fields = token.Split(':');
        return fields.Length == 4 && Stamp(fields[0]) == created && Stamp(fields[1]) >= created &&
            fields[2] == prompt.EnumerateRunes().Count().ToString(CultureInfo.InvariantCulture) &&
            fields[3] == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(prompt)));
    }
}
