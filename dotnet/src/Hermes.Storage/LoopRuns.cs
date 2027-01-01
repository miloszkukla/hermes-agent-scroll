using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    internal LoopRun BeginLoopRun(string id, long expectedRevision, DateTimeOffset? now = null) => Write(tx =>
    {
        var current = RequireLoop(tx, id, expectedRevision);
        var loop = current.Loop;
        if (loop.Status != LoopStatus.Paused || loop.TicksUsed >= loop.MaxTicks)
            throw new InvalidOperationException("Set a new loop to approve more ticks.");
        if (ReadGoal(tx, id)?.Goal.Status == GoalStatus.Running)
            throw new InvalidOperationException("Pause the running goal before starting a loop.");
        if (HasHeldInput(tx, id)) throw HeldLoopInput();

        // Fresh approval starts a new timer. A long pause never creates catch-up work.
        int wait = loop.TicksUsed > 0 ? 5 : loop.Later ? loop.DelaySeconds : 0;
        var due = (now ?? DateTimeOffset.UtcNow).ToUniversalTime().AddSeconds(wait);
        var active = loop with { Status = LoopStatus.Running, NextDueAt = due, Reason = null };
        var lease = new LoopEntry(active, current.Digest, Guid.NewGuid().ToString("N"), Boundary: AutomationTail(tx, id));
        return AsLoopRun(SaveLoop(tx, current, lease));
    });

    /// <summary>A tick is charged once before dispatch. Interruptions never refund work that may have run.</summary>
    internal LoopRun ChargeLoopTick(LoopRun run, DateTimeOffset? now = null) => Write(tx =>
    {
        var current = OwnedLoop(tx, run);
        var loop = current.Loop;
        if (current.TickId != null || loop.NextDueAt == null || loop.TicksUsed >= loop.MaxTicks ||
            AutomationTail(tx, loop.SessionId) != current.Boundary)
            throw LoopChanged();
        if (HasHeldInput(tx, loop.SessionId)) throw HeldLoopInput();
        var fired = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();
        if (fired < loop.NextDueAt) throw new InvalidOperationException("The next loop tick is not due yet.");
        var tick = current with
        {
            TickId = Guid.NewGuid().ToString("N"),
            Loop = loop with { TicksUsed = loop.TicksUsed + 1, LastFiredAt = fired, NextDueAt = null }
        };
        return AsLoopRun(SaveLoop(tx, current, tick));
    });

    internal LoopRun RecordLoopAnswer(LoopRun tick, long answerSequence) => Write(tx =>
    {
        var current = OwnedLoop(tx, tick);
        var loop = current.Loop;
        if (current.TickId == null || loop.LastAnswerSequence > current.Boundary ||
            !CurrentAnswer(tx, loop.SessionId, current.Boundary, answerSequence))
            throw LoopChanged();
        var answered = current with { Loop = loop with { LastAnswerSequence = answerSequence } };
        return AsLoopRun(SaveLoop(tx, current, answered));
    });

    internal LoopRun FinishLoopTick(LoopRun tick, string verdict, string reason, DateTimeOffset? now = null) => Write(tx =>
    {
        var current = OwnedLoop(tx, tick);
        var loop = current.Loop;
        if (current.TickId == null || loop.LastAnswerSequence is not long answer ||
            !CurrentAnswer(tx, loop.SessionId, current.Boundary, answer))
            throw LoopChanged();
        if (verdict is not ("done" or "continue" or "blocked" or "needs_user" or "needs_external" or "wait" or "error"))
            throw new ArgumentException("Unknown loop verdict.", nameof(verdict));

        reason = AutomationText(reason);
        var status = verdict == "done" ? LoopStatus.Done : LoopStatus.Paused;
        int delay = loop.DelaySeconds;
        string? digest = current.Digest;
        DateTimeOffset? due = null;
        if (verdict == "continue")
        {
            if (loop.TicksUsed >= loop.MaxTicks)
            {
                status = LoopStatus.Exhausted;
                reason = "Tick budget exhausted.";
            }
            else if (HasHeldInput(tx, loop.SessionId)) reason = "Paused for queued input.";
            else
            {
                status = LoopStatus.Running;
                if (loop.IntervalSeconds == null)
                {
                    digest = LoopDigest(tx, loop.SessionId, answer);
                    delay = digest == current.Digest ? Math.Min(delay * 2, 900) : 60;
                }
                // Calculate the next wakeup from turn completion, never from the previous deadline.
                due = (now ?? DateTimeOffset.UtcNow).ToUniversalTime().AddSeconds(delay);
            }
        }
        var state = loop with { Status = status, DelaySeconds = delay, NextDueAt = due, Reason = reason };
        var next = new LoopEntry(state, digest, status == LoopStatus.Running ? current.RunId : null, Boundary: answer);
        var saved = SaveLoop(tx, current, next);
        return new LoopRun(saved.Loop, tick.RunId, null);
    });

    internal SessionLoop StopLoopRun(LoopRun run, string reason) => Write(tx =>
        PauseLoop(tx, OwnedLoop(tx, run), reason));

    private static LoopRun AsLoopRun(LoopEntry entry) => new(entry.Loop, entry.RunId!, entry.TickId);

    private LoopEntry OwnedLoop(SqliteTransaction tx, LoopRun run)
    {
        var current = RequireLoop(tx, run.Loop.SessionId, run.Loop.Revision, allowRunning: true);
        if (current.Loop.Status != LoopStatus.Running || current.RunId != run.RunId || current.TickId != run.TickId)
            throw LoopChanged();
        return current;
    }

    private static InvalidOperationException HeldLoopInput() =>
        new("Review the queued input before continuing the loop.");

    [GeneratedRegex(@"\d{1,2}:\d{2}(?::\d{2})?|\d{4}-\d{2}-\d{2}|\b\d+(?:\.\d+)?\s*(?:s|secs?|seconds|m|mins?|minutes|h|hrs?|hours)\b",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex LoopTimeTokens();

    [GeneratedRegex(@"\s+", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex LoopSpaces();

    private static string LoopDigest(SqliteTransaction tx, string id, long answer)
    {
        // Compare only the committed report. Clock and duration changes should not reset the self-paced delay.
        using var select = Command(tx, "SELECT content FROM messages WHERE session_id=$id AND id=$answer",
            ("id", id), ("answer", answer));
        string report = (string)select.ExecuteScalar()!;
        string clean = LoopTimeTokens().Replace(report.ToLowerInvariant(), "");
        clean = LoopSpaces().Replace(clean, " ").Trim();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(clean)));
    }
}
