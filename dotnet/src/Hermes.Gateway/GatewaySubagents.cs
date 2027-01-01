using System.Text.Json;
using Hermes.Core;

namespace Hermes.Gateway;

// Tokens are local reference identities. Keeping a reviewed row must not retain the socket,
// credentials, parent transcript, or an entire obsolete session through a reconnect.
internal sealed record SubagentScope(object Connection, object Mount, long Generation);

/// <summary>One roster entry, bound to the exact parent mount that issued it. Never construct a control from an outcome.</summary>
public sealed class GatewaySubagent
{
    internal SubagentScope Scope { get; }
    internal double? StartStamp { get; }
    public string SessionId { get; }
    public string SubagentId { get; }
    public string? ParentId { get; }
    public string? ChildSessionId { get; }
    public string? DelegationId { get; }
    public int? TaskIndex { get; }
    public int Depth { get; }
    public string Goal { get; }
    public string? Model { get; }
    public DateTimeOffset? StartedAt { get; }
    public string Status { get; }
    public int ToolCount { get; }
    public string? LastTool { get; }
    public bool AcceptingSteer { get; }
    public bool CanSteer => Status == "running" && AcceptingSteer;
    public bool CanInterrupt => Status is "queued" or "running";

    internal GatewaySubagent(string sessionId, SubagentScope scope, JsonElement row)
    {
        SessionId = sessionId;
        Scope = scope;
        SubagentId = SubagentWire.Id(row, "subagent_id");
        ParentId = SubagentWire.OptionalId(row, "parent_id");
        ChildSessionId = SubagentWire.OptionalId(row, "child_session_id");
        DelegationId = SubagentWire.OptionalId(row, "delegation_id");
        TaskIndex = SubagentWire.Number(row, "task_index");
        Depth = SubagentWire.Number(row, "depth") ?? 0;
        Goal = SubagentWire.Text(row, "goal") ?? "";
        Model = SubagentWire.Text(row, "model", 1024);
        StartedAt = SubagentWire.Time(row, "started_at");
        StartStamp = StartedAt == null ? null : row.Get("started_at").GetDouble();
        Status = SubagentWire.Text(row, "status", 64) ?? "unknown";
        ToolCount = SubagentWire.Number(row, "tool_count") ?? 0;
        LastTool = SubagentWire.Text(row, "last_tool", 1024);
        AcceptingSteer = SubagentWire.OptionalFlag(row, "accepting_steer") == true;
    }

    // Tool progress can change between the user's selection and the preflight read.
    internal bool SameChild(GatewaySubagent other) =>
        Scope == other.Scope && SessionId == other.SessionId && SubagentId == other.SubagentId &&
        ParentId == other.ParentId && ChildSessionId == other.ChildSessionId && DelegationId == other.DelegationId &&
        TaskIndex == other.TaskIndex && StartStamp == other.StartStamp && Depth == other.Depth &&
        Model == other.Model && Goal == other.Goal && Status == other.Status;
}

public sealed record GatewayFailedDelegation(string DelegationId, int TaskIndex, string Status, string Goal,
    string? Error, DateTimeOffset? DispatchedAt, DateTimeOffset? CompletedAt)
{
    public override string ToString() => $"Failed delegation task {TaskIndex}";
}

public sealed record GatewayDelegationOutcome(string DelegationId, int TaskIndex, string Status,
    string? SubagentId = null, string? ChildSessionId = null);

public sealed record GatewaySubagents(string SessionId, IReadOnlyList<GatewaySubagent> Subagents,
    IReadOnlyList<GatewayFailedDelegation> Delegations, IReadOnlyList<GatewayDelegationOutcome> Outcomes);

/// <summary>Lifecycle metadata only. An event identifies a row to refresh, never a handle for steering.</summary>
public sealed record GatewaySubagentEvent(string Kind, string? SubagentId, string? ChildSessionId, string? DelegationId,
    string? ParentId, string? Model, string? Status, string? Goal, string? ToolName, string? Summary,
    int? Depth, int? TaskIndex, int? TaskCount, int? ToolCount)
{
    public override string ToString() => Kind;
}

public sealed class GatewaySubagentCursor
{
    internal SubagentScope Scope { get; }
    internal string Value { get; }
    public string SessionId { get; }
    public string SubagentId { get; }
    public string ChildSessionId { get; }

    internal GatewaySubagentCursor(SubagentScope scope, string value, string sessionId, string subagentId, string childSessionId) =>
        (Scope, Value, SessionId, SubagentId, ChildSessionId) = (scope, value, sessionId, subagentId, childSessionId);
}

public sealed record GatewaySubagentTranscript(string SessionId, string SubagentId, string? ChildSessionId, bool Available,
    bool Running, IReadOnlyList<ChatMessage> Messages, IReadOnlySet<long> PreviewSequences,
    GatewaySubagentCursor? NextCursor, bool Reset);

public sealed record GatewaySubagentTail(string SubagentId, bool Available, string Text, bool Truncated)
{
    public override string ToString() => Available ? "Subagent live tail" : "No live tail";
}

/// <summary>Queued means the child accepted the input. It can still finish before reading it.</summary>
public sealed record GatewaySubagentSteer(string SubagentId, bool Queued);

/// <summary>Found means the owner received the stop request for a live child. Completion is a separate event.</summary>
public sealed record GatewaySubagentInterrupt(string SubagentId, bool Found);
