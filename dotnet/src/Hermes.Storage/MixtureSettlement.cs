using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    private static void RequireSucceeded(SqliteTransaction tx, MixtureLease lease, int required)
    {
        using var select = Command(tx, """
            SELECT COUNT(*) FROM mixture_requests WHERE run_id=$run AND position<$count AND status=$success
            """, ("run", lease.Id), ("count", required), ("success", (int)MixtureRequestStatus.Succeeded));
        if ((long)select.ExecuteScalar()! != required)
            throw new InvalidOperationException("The required mixture requests have not all succeeded.");
    }

    // Reserve exactly once immediately before dispatch. A crash at the network
    // boundary leaves an unconfirmed request with unknown usage, never a retry.
    internal MixtureRequest BeginMixtureRequest(MixtureLease lease, int index, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        token.ThrowIfCancellationRequested();
        return Write(tx =>
        {
            token.ThrowIfCancellationRequested();
            var run = ActiveMixture(tx, lease);
            if ((uint)index >= (uint)run.Plan.Targets.Length) throw new ArgumentOutOfRangeException(nameof(index));
            if (index == run.Plan.Targets.Length - 1) RequireSucceeded(tx, lease, index);
            var target = run.Plan.Targets[index];
            var now = DateTimeOffset.UtcNow;
            using var insert = Command(tx, """
                INSERT INTO mixture_requests(run_id,position,route_id,origin,model,started)
                VALUES($run,$position,$route,$origin,$model,$now) ON CONFLICT(run_id,position) DO NOTHING
                """, ("run", lease.Id), ("position", index), ("route", target.Route.Id), ("origin", target.Route.Origin),
                ("model", target.Model), ("now", now.UtcTicks));
            if (insert.ExecuteNonQuery() != 1) throw MixtureChanged();
            RecordUsage(tx, lease.SessionId, DateOnly.FromDateTime(now.UtcDateTime), target.Model, 0, 0, 0, 1);
            var ticket = new MixtureRequest();
            _mixtureCalls.Add(ticket, new(lease, run, index, now));
            token.ThrowIfCancellationRequested();
            return ticket;
        });
    }

    private bool MixtureOwner(SqliteTransaction tx, MixtureLease lease, MixtureRun run, bool open = false)
    {
        using var current = Command(tx, """
            SELECT 1 FROM sessions s JOIN mixture_runs r ON r.session_id=s.id
            WHERE s.id=$id AND r.id=$run AND s.profile=$profile AND s.created=$created
                AND ($open=0 OR r.status=0)
                AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id)
            """, ("id", lease.SessionId), ("run", lease.Id), ("profile", Profile), ("created", run.Created), ("open", open));
        return current.ExecuteScalar() != null;
    }

    private bool FitsLedger(SqliteTransaction tx, TokenUsage usage)
    {
        if (usage.InputTokens < usage.CachedTokens || usage.InputTokens > long.MaxValue - usage.OutputTokens)
            return false;
        using var sums = Command(tx, """
            SELECT COALESCE(SUM(input_tokens),0),COALESCE(SUM(output_tokens),0)
            FROM sessions WHERE profile=$profile
            """, ("profile", Profile));
        using var row = sums.ExecuteReader();
        return row.Read() && row.GetInt64(0) <= long.MaxValue - usage.InputTokens &&
            row.GetInt64(1) <= long.MaxValue - usage.OutputTokens;
    }

    // Settling a bill has no authority to finish or resume a conversation. A
    // cancelled provider may report usage after the foreground turn has closed.
    internal bool SettleMixtureRequest(MixtureRequest request, bool succeeded, TokenUsage? usage)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (usage is { InputTokens: < 0 } or { OutputTokens: < 0 } or { CachedTokens: < 0 })
            throw new ArgumentOutOfRangeException(nameof(usage));
        if (!_mixtureCalls.TryGetValue(request, out var call)) return false;
        return Write(tx =>
        {
            if (!MixtureOwner(tx, call.Lease, call.Run)) return false;
            var target = call.Run.Plan.Targets[call.Index];
            // A malformed bill must not overflow a model or profile total. Seal
            // this request as failed with unknown usage, preserving earlier calls.
            bool accepted = usage == null || FitsLedger(tx, usage);
            if (!accepted) (succeeded, usage) = (false, null);
            using var settle = Command(tx, """
                UPDATE mixture_requests SET status=$status,input=$input,output=$output,cached=$cached
                WHERE run_id=$run AND position=$position AND status=0 AND started=$started
                    AND route_id=$route AND origin=$origin AND model=$model
                """, ("run", call.Lease.Id), ("position", call.Index), ("started", call.Started.UtcTicks),
                ("route", target.Route.Id), ("origin", target.Route.Origin), ("model", target.Model),
                ("status", (int)(succeeded ? MixtureRequestStatus.Succeeded : MixtureRequestStatus.Failed)),
                ("input", usage?.InputTokens), ("output", usage?.OutputTokens), ("cached", usage?.CachedTokens));
            if (settle.ExecuteNonQuery() != 1) return false;
            if (usage == null) return accepted;
            using var totals = Command(tx, """
                UPDATE sessions SET input_tokens=input_tokens+$input,output_tokens=output_tokens+$output
                WHERE id=$id AND profile=$profile;
                UPDATE usage_by_day SET input_tokens=input_tokens+$input,output_tokens=output_tokens+$output,
                    cached_tokens=cached_tokens+$cached
                WHERE session_id=$id AND day=$day AND model=$model
                """, ("input", usage.InputTokens), ("output", usage.OutputTokens), ("cached", usage.CachedTokens),
                ("id", call.Lease.SessionId), ("profile", Profile), ("model", target.Model),
                ("day", DateOnly.FromDateTime(call.Started.UtcDateTime).DayNumber));
            if (totals.ExecuteNonQuery() != 2) throw MixtureChanged();
            return true;
        });
    }

    internal bool FinishMixture(MixtureLease lease, MixtureStatus status, string? answer = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        token.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(status) || status == MixtureStatus.Incomplete) throw new ArgumentOutOfRangeException(nameof(status));
        if (status == MixtureStatus.Completed)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(answer);
            if (answer.Contains('\0') || SideText.GetByteCount(answer) > 12 * 1024)
                throw new ArgumentException("Choose a final answer of up to 12 KiB.", nameof(answer));
        }
        else if (answer != null) throw new ArgumentException("Only a complete turn can publish an answer.", nameof(answer));
        if (!_mixtureRuns.TryGetValue(lease, out var run)) return false;
        return Write(tx =>
        {
            token.ThrowIfCancellationRequested();
            if (!MixtureOwner(tx, lease, run, open: true)) return false;
            string id = lease.SessionId;
            var now = DateTimeOffset.UtcNow;
            if (status == MixtureStatus.Completed)
            {
                ActiveMixture(tx, lease);
                RequireSucceeded(tx, lease, run.Plan.Targets.Length);
                var user = InsertMessage(tx, id, new StoredMessage(new("user", run.Plan.Review.Prompt, Timestamp: now)));
                using var mark = Command(tx, "INSERT INTO mixture_prompts(message_id) VALUES($id)", ("id", user.Sequence));
                mark.ExecuteNonQuery();
                var reply = InsertMessage(tx, id, new StoredMessage(new("assistant", answer!, Timestamp: now)));
                RecordCompletion(tx, id, reply);
                using var touch = Command(tx, "UPDATE sessions SET updated=$now WHERE id=$id AND profile=$profile",
                    ("now", now.UtcTicks), ("id", id), ("profile", Profile));
                if (touch.ExecuteNonQuery() != 1) throw Missing();
            }
            using var finish = Command(tx, """
                UPDATE mixture_runs SET status=$status,finished=MAX(started,$now)
                WHERE id=$run AND session_id=$id AND status=0
                """, ("run", lease.Id), ("id", id), ("now", now.UtcTicks), ("status", (int)status));
            bool changed = finish.ExecuteNonQuery() == 1;
            if (!changed && status == MixtureStatus.Completed) throw MixtureChanged();
            token.ThrowIfCancellationRequested();
            return changed;
        });
    }
}
