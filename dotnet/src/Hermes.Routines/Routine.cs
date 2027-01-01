namespace Hermes.Routines;

/// <summary>Pin a locally authorized destination without storing its transport credentials.</summary>
public sealed record ReportTarget(string Alias, string Fingerprint);

public sealed record RoutineDraft(
    string Name,
    string Prompt,
    string Schedule,
    string? TimeZone = null,
    bool Paused = false,
    int? Repeat = null,
    bool? CatchUp = null,
    int? GraceMinutes = null,
    string? Workspace = null,
    int? JitterSeconds = null,
    ReportTarget? Delivery = null);

public sealed record Routine(
    string Id,
    RoutineDraft Draft,
    DateTimeOffset CreatedAt,
    DateTimeOffset? NextRunAt,
    int RunCount = 0,
    DateTimeOffset? LastRunAt = null,
    RoutineRunStatus? LastStatus = null,
    string? LastError = null)
{
    public string Name => Draft.Name;
    public string Prompt => Draft.Prompt;
    public string Schedule => Draft.Schedule;
    public string? TimeZone => Draft.TimeZone;
    public string? Workspace => Draft.Workspace;
    public bool Paused => Draft.Paused;
    public bool Running => LastStatus == RoutineRunStatus.Running;
    public bool Completed => !Running && !Paused && NextRunAt is null;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsOneShot
    {
        get
        {
            try { return RoutineSchedule.Parse(Schedule, null, TimeZoneInfo.Utc).Once; }
            catch (ArgumentException) { return false; } // A retired schedule may still need editing.
        }
    }
}

public enum RoutineRunStatus
{
    Running,
    Succeeded,
    Failed,
    Cancelled,
    Interrupted,
    Missed
}

public sealed record RoutineRun(
    string Id,
    string RoutineId,
    DateTimeOffset? ScheduledAt,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    RoutineRunStatus Status,
    bool Manual,
    string? Output = null,
    string? Error = null,
    int MissedCount = 0)
{
    public string RoutineName { get; init; } = "";
    public string? SessionId { get; init; }
    public bool Unread { get; init; }
}
