using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public enum LoopStatus { Paused, Running, Done, Exhausted }

public sealed record SessionLoop(
    string SessionId, string Prompt, int? IntervalSeconds, int MaxTicks, bool Later, string? Until,
    LoopStatus Status, int TicksUsed, long Revision, int DelaySeconds, DateTimeOffset? NextDueAt,
    DateTimeOffset? LastFiredAt, long? LastAnswerSequence, string? Reason, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

internal sealed record LoopRun(SessionLoop Loop, string RunId, string? TickId);

public sealed partial class SessionStore
{
    private sealed record LoopEntry(SessionLoop Loop, string? Digest = null, string? RunId = null, string? TickId = null,
        long Boundary = 0);

    private static void LoopSchema(SqliteTransaction tx)
    {
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS session_loops (
                revision INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id TEXT NOT NULL UNIQUE REFERENCES sessions(id) ON DELETE CASCADE,
                prompt TEXT NOT NULL,
                interval_seconds INTEGER CHECK(interval_seconds BETWEEN 30 AND 86400),
                max_ticks INTEGER NOT NULL CHECK(max_ticks BETWEEN 1 AND 100),
                later INTEGER NOT NULL CHECK(later IN (0,1)),
                until_text TEXT,
                status INTEGER NOT NULL CHECK(status IN (0,1,2,3)),
                ticks_used INTEGER NOT NULL CHECK(ticks_used BETWEEN 0 AND max_ticks),
                delay_seconds INTEGER NOT NULL CHECK(delay_seconds BETWEEN 30 AND 86400),
                next_due INTEGER,
                last_fired INTEGER,
                last_answer INTEGER CHECK(last_answer > 0),
                reason TEXT,
                created INTEGER NOT NULL,
                updated INTEGER NOT NULL,
                digest TEXT,
                run_id TEXT,
                tick_id TEXT,
                boundary INTEGER NOT NULL CHECK(boundary >= 0),
                CHECK((status=1) = (run_id IS NOT NULL)),
                CHECK(tick_id IS NULL OR run_id IS NOT NULL),
                CHECK((status=1 AND tick_id IS NULL) = (next_due IS NOT NULL)),
                CHECK((ticks_used>0) = (last_fired IS NOT NULL)),
                CHECK(status<>3 OR ticks_used=max_ticks)
            ) STRICT;
            """);
        schema.ExecuteNonQuery();
    }

    /// <summary>Reading a saved schedule does not authorize timers, replay or new turns.</summary>
    public SessionLoop? GetLoop(string id) => Read(tx => ReadLoop(tx, id)?.Loop);

    /// <summary>Set or replace a paused schedule. A missing interval selects self-paced wakeups.</summary>
    public SessionLoop SetLoop(string id, string prompt, int? intervalSeconds, int maxTicks, bool later = false,
        string? until = null, long expectedRevision = 0) => Write(tx =>
    {
        var current = LoopForChange(tx, id, expectedRevision);
        if (intervalSeconds is < 30 or > 86400)
            throw new ArgumentOutOfRangeException(nameof(intervalSeconds), "Use a loop interval of 30 seconds to one day.");
        if (maxTicks is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(maxTicks), "Choose a loop budget of 1–100 ticks.");
        var now = DateTimeOffset.UtcNow;
        var loop = new SessionLoop(id, AutomationText(prompt), intervalSeconds, maxTicks, later,
            until == null ? null : AutomationText(until), LoopStatus.Paused, 0, 0, intervalSeconds ?? 60,
            null, null, null, null, now, now);
        return SaveLoop(tx, current, new(loop)).Loop;
    });

    public SessionLoop PauseLoop(string id, long expectedRevision, string reason = "Paused") => Write(tx =>
    {
        var current = RequireLoop(tx, id, expectedRevision, allowRunning: true);
        if (current.Loop.Status is LoopStatus.Done or LoopStatus.Exhausted)
            throw new InvalidOperationException("The loop has already stopped.");
        return PauseLoop(tx, current, reason);
    });

    public void ClearLoop(string id, long expectedRevision) => Write(tx =>
        RemoveLoop(tx, RequireLoop(tx, id, expectedRevision)));

    private SessionLoop PauseLoop(SqliteTransaction tx, LoopEntry current, string reason)
    {
        var paused = current.Loop with { Status = LoopStatus.Paused, NextDueAt = null, Reason = AutomationText(reason) };
        return SaveLoop(tx, current, new(paused, current.Digest)).Loop;
    }

    private static InvalidOperationException LoopChanged() =>
        new("The loop or conversation changed. Reload its status before continuing.");

    private LoopEntry? LoopForChange(SqliteTransaction tx, string id, long revision, bool allowRunning = false)
    {
        var session = Require(tx, id);
        if (session.ApiManaged || session.Archived)
            throw new InvalidOperationException("Choose an active private chat to change its loop.");
        var current = ReadLoop(tx, id);
        if ((current?.Loop.Revision ?? 0) != revision) throw LoopChanged();
        if (!allowRunning && current?.Loop.Status == LoopStatus.Running)
            throw new InvalidOperationException("Pause the running loop before changing or restarting it.");
        return current;
    }

    private LoopEntry RequireLoop(SqliteTransaction tx, string id, long revision, bool allowRunning = false) =>
        LoopForChange(tx, id, revision, allowRunning) ?? throw LoopChanged();

    private LoopEntry? ReadLoop(SqliteTransaction tx, string id)
    {
        using var query = Command(tx, """
            SELECT l.prompt, l.interval_seconds, l.max_ticks, l.later, l.until_text, l.status, l.ticks_used,
                   l.revision, l.delay_seconds, l.next_due, l.last_fired, l.last_answer, l.reason, l.created,
                   l.updated, l.digest, l.run_id, l.tick_id, l.boundary
            FROM session_loops l JOIN sessions s ON s.id=l.session_id
            WHERE s.id=$id AND s.profile=$profile AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id)
            """, ("id", id), ("profile", Profile));
        using var row = query.ExecuteReader();
        if (!row.Read()) return null;
        var loop = new SessionLoop(id, row.GetString(0), row.IsDBNull(1) ? null : row.GetInt32(1), row.GetInt32(2),
            row.GetBoolean(3), Text(row, 4), (LoopStatus)row.GetInt32(5), row.GetInt32(6), row.GetInt64(7), row.GetInt32(8),
            row.IsDBNull(9) ? null : Utc(row.GetInt64(9)), row.IsDBNull(10) ? null : Utc(row.GetInt64(10)),
            row.IsDBNull(11) ? null : row.GetInt64(11), Text(row, 12), Utc(row.GetInt64(13)), Utc(row.GetInt64(14)));
        return new(loop, Text(row, 15), Text(row, 16), Text(row, 17), row.GetInt64(18));
    }

    private void RemoveLoop(SqliteTransaction tx, LoopEntry prior)
    {
        using var remove = Command(tx, """
            DELETE FROM session_loops
            WHERE session_id=$id AND revision=$revision AND run_id IS $run AND tick_id IS $tick
                AND EXISTS(SELECT 1 FROM sessions WHERE id=$id AND profile=$profile)
            """, ("id", prior.Loop.SessionId), ("profile", Profile), ("revision", prior.Loop.Revision),
            ("run", prior.RunId), ("tick", prior.TickId));
        if (remove.ExecuteNonQuery() != 1) throw LoopChanged();
    }

    // Replacement under the writer lock gives each state a fresh, never recycled revision.
    private LoopEntry SaveLoop(SqliteTransaction tx, LoopEntry? prior, LoopEntry next)
    {
        if (prior != null) RemoveLoop(tx, prior);
        var loop = next.Loop with { UpdatedAt = DateTimeOffset.UtcNow };
        using var insert = Command(tx, """
            INSERT INTO session_loops(session_id, prompt, interval_seconds, max_ticks, later, until_text, status,
                ticks_used, delay_seconds, next_due, last_fired, last_answer, reason, created, updated,
                digest, run_id, tick_id, boundary)
            SELECT s.id,$prompt,$interval,$max,$later,$until,$status,$used,$delay,$due,$fired,$answer,
                   $reason,$created,$updated,$digest,$run,$tick,$boundary
            FROM sessions s WHERE s.id=$id AND s.profile=$profile AND s.archived=0
                AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id)
            RETURNING revision
            """, ("id", loop.SessionId), ("profile", Profile), ("prompt", loop.Prompt),
            ("interval", loop.IntervalSeconds), ("max", loop.MaxTicks), ("later", loop.Later), ("until", loop.Until),
            ("status", (int)loop.Status), ("used", loop.TicksUsed), ("delay", loop.DelaySeconds),
            ("due", loop.NextDueAt?.UtcTicks), ("fired", loop.LastFiredAt?.UtcTicks), ("answer", loop.LastAnswerSequence),
            ("reason", loop.Reason), ("created", loop.CreatedAt.UtcTicks), ("updated", loop.UpdatedAt.UtcTicks),
            ("digest", next.Digest), ("run", next.RunId), ("tick", next.TickId), ("boundary", next.Boundary));
        if (insert.ExecuteScalar() is not long revision) throw LoopChanged();
        return next with { Loop = loop with { Revision = revision } };
    }
}
