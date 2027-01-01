using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public enum GoalStatus { Paused, Running, Done }

public sealed record SessionGoal(
    string SessionId, string Objective, IReadOnlyList<string> Criteria, GoalStatus Status,
    int TurnsUsed, int MaxTurns, long TotalTurns, long Revision, long? LastAnswerSequence,
    string? Verdict, string? Reason, int? WaitSeconds, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public GoalContract? Contract { get; init; }
}

// Run credentials are never returned by GetGoal, included in chat exports or restored from a backup.
internal sealed record GoalRun(SessionGoal Goal, string RunId, string? StepId);

public sealed partial class SessionStore
{
    private sealed record GoalEntry(SessionGoal Goal, string? RunId = null, string? StepId = null, long Boundary = 0);

    private static void GoalSchema(SqliteTransaction tx)
    {
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS session_goals (
                revision INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id TEXT NOT NULL UNIQUE REFERENCES sessions(id) ON DELETE CASCADE,
                objective TEXT NOT NULL,
                criteria TEXT NOT NULL,
                status INTEGER NOT NULL CHECK(status IN (0,1,2)),
                turns_used INTEGER NOT NULL CHECK(turns_used BETWEEN 0 AND max_turns),
                max_turns INTEGER NOT NULL CHECK(max_turns BETWEEN 1 AND 250),
                total_turns INTEGER NOT NULL CHECK(total_turns >= turns_used),
                last_answer INTEGER CHECK(last_answer > 0),
                verdict TEXT,
                reason TEXT,
                wait_seconds INTEGER CHECK(wait_seconds BETWEEN 1 AND 1800),
                created INTEGER NOT NULL,
                updated INTEGER NOT NULL,
                run_id TEXT,
                step_id TEXT,
                boundary INTEGER NOT NULL CHECK(boundary >= 0),
                CHECK((status=1) = (run_id IS NOT NULL)),
                CHECK(step_id IS NULL OR run_id IS NOT NULL)
            ) STRICT;
            """);
        schema.ExecuteNonQuery();
    }

    /// <summary>A running goal is informational after a restart. Only an explicit pause can revoke its owner.</summary>
    public SessionGoal? GetGoal(string id) => Read(tx => ReadGoal(tx, id)?.Goal);

    /// <summary>Revision zero creates a new, paused goal. Replacing an existing one requires its current revision.</summary>
    public SessionGoal SetGoal(string id, string objective, int maxTurns, IReadOnlyList<string>? criteria = null,
        long expectedRevision = 0, GoalContract? contract = null) => Write(tx =>
    {
        var current = GoalForChange(tx, id, expectedRevision);
        return SaveGoal(tx, current, new(NewGoal(id, objective, maxTurns, criteria, contract))).Goal;
    });

    private static SessionGoal NewGoal(string id, string objective, int maxTurns, IReadOnlyList<string>? criteria,
        GoalContract? contract)
    {
        var now = DateTimeOffset.UtcNow;
        return new SessionGoal(id, AutomationText(objective), GoalCriteria(criteria ?? []), GoalStatus.Paused,
            0, GoalBudget(maxTurns), 0, 0, null, null, null, null, now, now) { Contract = contract };
    }

    public SessionGoal EditGoal(string id, long expectedRevision, string objective, IReadOnlyList<string>? criteria = null,
        int? maxTurns = null, GoalContract? contract = null, bool changeContract = false) => Write(tx =>
    {
        var current = RequireGoal(tx, id, expectedRevision);
        var edited = EditedGoal(current, objective, criteria, maxTurns, changeContract ? contract : current.Goal.Contract);
        return SaveGoal(tx, current, new(edited)).Goal;
    });

    private static SessionGoal EditedGoal(GoalEntry current, string objective, IReadOnlyList<string>? criteria,
        int? maxTurns, GoalContract? contract)
    {
        int budget = GoalBudget(maxTurns ?? current.Goal.MaxTurns);
        return current.Goal with
        {
            Objective = AutomationText(objective), Criteria = GoalCriteria(criteria ?? current.Goal.Criteria),
            MaxTurns = budget, TurnsUsed = budget == current.Goal.MaxTurns ? current.Goal.TurnsUsed : 0,
            Status = GoalStatus.Paused, Verdict = null, Reason = null, WaitSeconds = null, Contract = contract
        };
    }

    public SessionGoal PauseGoal(string id, long expectedRevision, string reason = "Paused") => Write(tx =>
    {
        var current = RequireGoal(tx, id, expectedRevision, allowRunning: true);
        if (current.Goal.Status == GoalStatus.Done)
            throw new InvalidOperationException("The goal is already complete.");
        return PauseGoal(tx, current, reason);
    });

    public void ClearGoal(string id, long expectedRevision) => Write(tx =>
        RemoveGoal(tx, RequireGoal(tx, id, expectedRevision)));

    private SessionGoal PauseGoal(SqliteTransaction tx, GoalEntry current, string reason)
    {
        var paused = current.Goal with
        {
            Status = GoalStatus.Paused, Reason = AutomationText(reason), Verdict = null, WaitSeconds = null
        };
        return SaveGoal(tx, current, new(paused)).Goal;
    }

    private static IReadOnlyList<string> GoalCriteria(IReadOnlyList<string> criteria)
    {
        var count = criteria.Count;
        if (count is < 0 or > 16)
            throw new ArgumentException("A goal can have at most 16 criteria.", nameof(criteria));
        var copy = new string[count];
        int remaining = 4000;
        for (int i = 0; i < copy.Length; i++)
        {
            string item = criteria[i];
            copy[i] = AutomationText(item);
            _ = GoalUtf8.GetByteCount(copy[i]);
            remaining -= item.Length;
            if (remaining < 0)
                throw new ArgumentException("Goal criteria can contain at most 4,000 characters in total.", nameof(criteria));
        }
        return Array.AsReadOnly(copy);
    }

    private static int GoalBudget(int turns) => turns is >= 1 and <= 250 ? turns
        : throw new ArgumentOutOfRangeException(nameof(turns), "Choose a goal budget of 1–250 turns.");

    private static InvalidOperationException GoalChanged() =>
        new("The goal or conversation changed. Reload its status before continuing.");

    private GoalEntry? GoalForChange(SqliteTransaction tx, string id, long revision, bool allowRunning = false)
    {
        var session = Require(tx, id);
        if (session.ApiManaged || session.Archived)
            throw new InvalidOperationException("Choose an active private chat to change its goal.");
        var current = ReadGoal(tx, id);
        if ((current?.Goal.Revision ?? 0) != revision) throw GoalChanged();
        if (!allowRunning && current?.Goal.Status == GoalStatus.Running)
            throw new InvalidOperationException("Pause the running goal before changing or restarting it.");
        return current;
    }

    private GoalEntry RequireGoal(SqliteTransaction tx, string id, long revision, bool allowRunning = false) =>
        GoalForChange(tx, id, revision, allowRunning) ?? throw GoalChanged();

    private GoalEntry? ReadGoal(SqliteTransaction tx, string id)
    {
        using var query = Command(tx, """
            SELECT CASE WHEN octet_length(g.objective)>12000 THEN X'' ELSE CAST(g.objective AS BLOB) END,
                   CASE WHEN octet_length(g.criteria)>49152 THEN X'' ELSE CAST(g.criteria AS BLOB) END,
                   g.status, g.turns_used, g.max_turns, g.total_turns, g.revision, g.last_answer,
                   CASE WHEN octet_length(g.verdict)>32 THEN X'' ELSE CAST(g.verdict AS BLOB) END,
                   CASE WHEN octet_length(g.reason)>12000 THEN X'' ELSE CAST(g.reason AS BLOB) END,
                   g.wait_seconds, g.created, g.updated,
                   CASE WHEN octet_length(g.run_id)>32 THEN X'' ELSE CAST(g.run_id AS BLOB) END,
                   CASE WHEN octet_length(g.step_id)>32 THEN X'' ELSE CAST(g.step_id AS BLOB) END, g.boundary
            FROM session_goals g JOIN sessions s ON s.id=g.session_id
            WHERE s.id=$id AND s.profile=$profile AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id)
            """, ("id", id), ("profile", Profile));
        using var row = query.ExecuteReader();
        if (!row.Read()) return null;
        return DecodeGoal(row, id);
    }

    // Write holds SQLite's writer lock over validation, removal and insert. AUTOINCREMENT
    // issues a fresh revision even if the previous goal was cleared and recreated.
    private void RemoveGoal(SqliteTransaction tx, GoalEntry prior)
    {
        using var remove = Command(tx, """
            DELETE FROM session_goals
            WHERE session_id=$id AND revision=$revision AND run_id IS $run AND step_id IS $step
                AND EXISTS(SELECT 1 FROM sessions WHERE id=$id AND profile=$profile)
            """, ("id", prior.Goal.SessionId), ("profile", Profile), ("revision", prior.Goal.Revision),
            ("run", prior.RunId), ("step", prior.StepId));
        if (remove.ExecuteNonQuery() != 1) throw GoalChanged();
    }

    private GoalEntry SaveGoal(SqliteTransaction tx, GoalEntry? prior, GoalEntry next)
    {
        var criteria = EncodeGoalCriteria(next.Goal);
        if (prior != null) RemoveGoal(tx, prior);
        var goal = next.Goal with { UpdatedAt = DateTimeOffset.UtcNow };
        using var insert = Command(tx, """
            INSERT INTO session_goals(session_id, objective, criteria, status, turns_used, max_turns, total_turns,
                last_answer, verdict, reason, wait_seconds, created, updated, run_id, step_id, boundary)
            SELECT s.id,$objective,$criteria,$status,$used,$max,$total,$answer,$verdict,$reason,$wait,
                   $created,$updated,$run,$step,$boundary
            FROM sessions s WHERE s.id=$id AND s.profile=$profile AND s.archived=0
                AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id)
            RETURNING revision
            """, ("id", goal.SessionId), ("profile", Profile), ("objective", goal.Objective),
            ("criteria", criteria), ("status", (int)goal.Status),
            ("used", goal.TurnsUsed), ("max", goal.MaxTurns), ("total", goal.TotalTurns),
            ("answer", goal.LastAnswerSequence), ("verdict", goal.Verdict), ("reason", goal.Reason),
            ("wait", goal.WaitSeconds), ("created", goal.CreatedAt.UtcTicks), ("updated", goal.UpdatedAt.UtcTicks),
            ("run", next.RunId), ("step", next.StepId), ("boundary", next.Boundary));
        if (insert.ExecuteScalar() is not long revision) throw GoalChanged();
        if (prior == null) MarkGoalCreated(tx, goal.SessionId);
        return next with { Goal = goal with { Revision = revision } };
    }
}
