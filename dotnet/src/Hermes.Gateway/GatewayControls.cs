using System.Globalization;
using System.Text.Json.Serialization;

namespace Hermes.Gateway;

public enum GatewayControlAction
{
    GoalEdit, GoalPause, GoalResume, GoalClear, GoalUnwait,
    SubgoalAdd, SubgoalRemove, SubgoalClear,
    LoopPause, LoopResume, LoopStop,
    HeartbeatPause, HeartbeatResume, HeartbeatClear
}

public sealed record GatewayGoalContract(string Outcome, string Verification, string Constraints,
    string Boundaries, string StopWhen);

/// <summary>Owner-reported goal checks are descriptive. The client never executes them.</summary>
public sealed record GatewayGoalGate(string Command, int TimeoutSeconds, int MaxRetries, int Attempts, int? LastExitCode);

public sealed record GatewayGoalWait(string Type, string Reason, double? UntilAt, string? SessionId, int? Pid);

public sealed record GatewayGoal(string Title, string Status, int TurnsUsed, int MaxTurns, GatewayGoalContract Contract,
    IReadOnlyList<string> Subgoals, IReadOnlyList<GatewayGoalGate> Gates, double? CreatedAt, double? UpdatedAt,
    string? PausedReason, string? LastVerdict, string? LastReason, GatewayGoalWait? WaitBarrier)
{
    public bool BudgetSpent => Status == "paused" && WaitBarrier == null &&
        PausedReason?.StartsWith("turn budget exhausted", StringComparison.Ordinal) == true;

    // The last verdict survives a manual pause or resume. It alone does not describe the current state.
    public string DisplayStatus => Status switch
    {
        _ when WaitBarrier != null => "Waiting",
        "paused" when PausedReason?.StartsWith("waiting on you:", StringComparison.Ordinal) == true => "Waiting for you",
        "paused" when LastVerdict == "blocked" &&
            PausedReason?.StartsWith("judged unachievable", StringComparison.Ordinal) == true => "Blocked",
        "paused" when BudgetSpent => "Turn limit reached",
        "paused" => "Paused",
        "done" => "Done",
        _ => "Active"
    };
}

public sealed record GatewayLoop(string Prompt, string Status, string Mode, double IntervalSeconds,
    double CurrentDelay, int Times, string Until, int MaxTicks, int TicksFired, double CreatedAt,
    double LastFiredAt, double NextDueAt, bool AwaitingResponse, bool DeferredByGoal, string? PausedReason,
    string? LastStopReason)
{
    public string DisplayStatus => Status switch
    {
        "done" => "Done",
        "paused" => "Paused",
        _ when AwaitingResponse => "Awaiting response",
        _ when DeferredByGoal => "Waiting for goal",
        _ => "Active"
    };

    public string Cadence => Mode == "self_paced"
        ? CurrentDelay > 0 ? $"Self-paced · {Duration(CurrentDelay)}" : "Self-paced"
        : $"Every {Duration(IntervalSeconds)}";

    internal static string Duration(double seconds)
    {
        if (seconds <= 0) return "0s";
        if (seconds % 86400 == 0) return (seconds / 86400).ToString(CultureInfo.InvariantCulture) + "d";
        if (seconds % 3600 == 0) return (seconds / 3600).ToString(CultureInfo.InvariantCulture) + "h";
        if (seconds % 60 == 0) return (seconds / 60).ToString(CultureInfo.InvariantCulture) + "m";
        return seconds.ToString("0.###", CultureInfo.InvariantCulture) + "s";
    }
}

public sealed record GatewayHeartbeat(string Prompt, string Status, int IntervalSeconds, double CreatedAt,
    double LastFiredAt, int FireCount)
{
    public string DisplayStatus => Status == "paused" ? "Paused" : "Active";
    public string Cadence => $"Every {GatewayLoop.Duration(IntervalSeconds)}";
}

/// <summary>A full replacement. Revision is opaque and can be empty, and timestamps are Unix seconds.</summary>
public sealed record GatewayControlSnapshot(string SessionId, string Revision, double UpdatedAt,
    GatewayGoal? Goal, GatewayLoop? Loop, GatewayHeartbeat? Heartbeat)
{
    public bool IsEmpty => Goal == null && Loop == null && Heartbeat == null;

    /// <summary>Check the card's current state. Authorization is enforced by the owner on every action.</summary>
    public bool Can(GatewayControlAction action) => action switch
    {
        GatewayControlAction.GoalEdit or GatewayControlAction.SubgoalAdd => Goal?.Status is "active" or "paused",
        GatewayControlAction.GoalPause => Goal?.Status == "active",
        GatewayControlAction.GoalResume => Goal?.Status == "paused",
        GatewayControlAction.GoalClear => Goal != null,
        GatewayControlAction.GoalUnwait => Goal is { Status: "active", WaitBarrier: not null },
        GatewayControlAction.SubgoalRemove or GatewayControlAction.SubgoalClear =>
            Goal is { Status: "active" or "paused", Subgoals.Count: > 0 },
        GatewayControlAction.LoopPause => Loop?.Status == "active",
        GatewayControlAction.LoopResume => Loop?.Status == "paused",
        // Upstream routes /loop stop to a saved heartbeat when the loop is already done.
        GatewayControlAction.LoopStop => Loop != null && (Loop.Status != "done" || Heartbeat == null),
        GatewayControlAction.HeartbeatPause => Heartbeat?.Status == "active",
        GatewayControlAction.HeartbeatResume => Heartbeat?.Status == "paused",
        GatewayControlAction.HeartbeatClear => Heartbeat != null,
        _ => false
    };

    internal bool SameCards(GatewayControlSnapshot other)
    {
        if (SessionId != other.SessionId || Revision != other.Revision || UpdatedAt != other.UpdatedAt ||
            Loop != other.Loop || Heartbeat != other.Heartbeat)
            return false;
        if (Goal == null || other.Goal == null) return Goal == other.Goal;
        return Goal.Subgoals.SequenceEqual(other.Goal.Subgoals) && Goal.Gates.SequenceEqual(other.Goal.Gates) &&
            Goal == other.Goal with { Subgoals = Goal.Subgoals, Gates = Goal.Gates };
    }
}

/// <summary>A send directive can include an owner-generated prompt and a round token.
/// No model turn is submitted by the control client.</summary>
public sealed record GatewayControlDispatch(string Type, string? Output, string? Notice,
    [property: JsonIgnore] string? Message, string? Display, [property: JsonIgnore] string? GoalResume)
{
    public override string ToString() => Type;
}

public sealed record GatewayControlResult(GatewayControlSnapshot Control, GatewayControlDispatch Dispatch);
