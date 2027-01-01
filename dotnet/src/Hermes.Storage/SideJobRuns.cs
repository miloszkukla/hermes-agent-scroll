using Hermes.Context;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    internal (SessionInfo Session, SessionRoute? Route) ReadSideDestination(string id, bool apiManaged = false,
        string? expectedWorkspace = null) => Read(tx => SideDestination(tx, id, apiManaged, expectedWorkspace));

    internal SideJobLease StartSideJob(SessionInfo session, SessionRoute? route, SideJobKind kind, string model,
        SideQuestionSnapshot? review = null, IEnumerable<string>? knownSecrets = null) =>
        ReserveSideJob(session, route, kind, model, review, knownSecrets, null, null) ?? throw SideLimit();

    internal SideJobLease StartApiSideJob(SessionInfo session, SessionRoute? route, SideJobKind kind, string model,
        string? expectedWorkspace, string operationId, SideQuestionSnapshot? review = null,
        IEnumerable<string>? knownSecrets = null)
    {
        if (!ValidSideId(operationId)) throw new ArgumentException("Expected a server operation ID.", nameof(operationId));
        return ReserveSideJob(session, route, kind, model, review, knownSecrets, expectedWorkspace, operationId) ?? throw SideLimit();
    }

    private static InvalidOperationException SideLimit() =>
        new("This chat already has the maximum number of active side jobs.");

    internal SideJobLease? TryStartSideExecution(SessionInfo session, SessionRoute? route, SideJobKind kind, string model,
        SideQuestionSnapshot? review, IEnumerable<string>? knownSecrets, string? expectedWorkspace, string? operation) =>
        ReserveSideJob(session, route, kind, model, review, knownSecrets, expectedWorkspace, operation, supervised: true);

    private SideJobLease? ReserveSideJob(SessionInfo session, SessionRoute? route, SideJobKind kind, string model,
        SideQuestionSnapshot? review, IEnumerable<string>? knownSecrets, string? expectedWorkspace, string? operation,
        bool supervised = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (operation != null && !ValidSideId(operation))
            throw new ArgumentException("Expected a server operation ID.", nameof(operation));
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        if ((kind == SideJobKind.Review) != (review != null))
            throw new ArgumentException("Only a review requires a conversation snapshot.", nameof(review));
        string id = session.Id;
        bool api = operation != null;
        if (session.ApiManaged != api || session.Archived || api && session.Workspace != expectedWorkspace) throw Missing();
        var label = SideModel(model, knownSecrets);
        SideJobLease? pending = null;
        try { return Write(Reserve); }
        catch { pending?.Dispose(); throw; }

        SideJobLease? Reserve(SqliteTransaction tx)
        {
            var (current, destination) = SideDestination(tx, id, api, expectedWorkspace);
            if (current.Archived || current.CreatedAt != session.CreatedAt || current.Workspace != session.Workspace ||
                current.Model != session.Model || destination != route)
                throw new InvalidOperationException("The selected conversation changed. Review the destination again.");
            if (review != null && (review.Session != session || review.Route != route || review.Messages.Count == 0 ||
                !ReviewStillAvailable(tx, id, review) || !review.Claim(this)))
                throw new InvalidOperationException("Review a fresh snapshot of this conversation.");

            RecoverSideJobs(tx, id, api);
            if (!SideExecutionAvailable(tx, id, api)) return null;
            if (api)
            {
                using var admit = Command(tx, """
                    INSERT INTO api_side_admissions(session_id,nonce) VALUES($id,$operation) ON CONFLICT DO NOTHING
                    """, ("id", id), ("operation", operation));
                if (admit.ExecuteNonQuery() != 1)
                    throw new InvalidOperationException("This side request was already admitted.");
            }

            EnsureWorkerLifetime(tx);
            var receipt = new SideJobReceipt(operation ?? Guid.NewGuid().ToString("N"), id, kind,
                SideJobStatus.Running, label, null, new(0, 0), 0, DateTimeOffset.UtcNow, null);
            var lease = pending = new SideJobLease(this, receipt, api);
            lease.Activate(CreateLifetime(tx, lease.Ticket, MarkerKind.Execution));
            using var insert = Command(tx, """
                INSERT INTO side_jobs(id,session_id,api,kind,status,model,started,owner,ticket)
                VALUES($job,$id,$api,$kind,0,$model,$now,$owner,$ticket)
                """, ("job", receipt.Id), ("id", id), ("api", api), ("kind", (int)kind),
                ("model", api ? "" : label), ("now", receipt.StartedAt.UtcTicks), ("owner", _workerOwner),
                ("ticket", lease.Ticket));
            insert.ExecuteNonQuery();
            if (supervised)
            {
                using var hold = Command(tx, "INSERT INTO side_executions(session_id,api,ticket) VALUES($id,$api,$ticket)",
                    ("id", id), ("api", api), ("ticket", lease.Ticket));
                hold.ExecuteNonQuery();
            }
            return lease;
        }
    }

    private const string WithheldModel = "[model withheld]";

    private static string SideModel(string model, IEnumerable<string>? knownSecrets)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        if (model.Length > 512 || model.Any(c => !char.IsLetterOrDigit(c) && !"._-:+/".Contains(c)) ||
            model.Split('/').Any(s => s is "" or "." or ".." || s.EndsWith(':')) ||
            SecretRedactor.Redact(model) != model)
            return WithheldModel;
        int remaining = 256;
        foreach (var secret in knownSecrets ?? [])
            if (--remaining < 0 || !string.IsNullOrEmpty(secret) && model.Contains(secret, StringComparison.Ordinal))
                return WithheldModel;
        return model;
    }

    private static long SideRevision(SqliteTransaction tx, string id)
    {
        using var select = Command(tx, "SELECT revision FROM prompt_revisions WHERE session_id=$id", ("id", id));
        return (long?)select.ExecuteScalar() ?? 0;
    }

    // Ordinary foreground appends and hidden compactions do not invalidate approved visible
    // text. A replaced message or a rewind through the approved boundary does.
    private static bool ReviewStillAvailable(SqliteTransaction tx, string id, SideQuestionSnapshot review)
    {
        if (SideRevision(tx, id) != review.Revision) return false;
        using var check = Command(tx, "SELECT 1 FROM messages WHERE session_id=$id AND id=$tail AND visible=1",
            ("id", id), ("tail", review.LastSequence));
        return check.ExecuteScalar() != null;
    }

    internal bool TryAddSideJobUsage(SideJobLease lease, TokenUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        ArgumentOutOfRangeException.ThrowIfNegative(usage.InputTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(usage.OutputTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(usage.CachedTokens);
        return ChangeSideJob(lease, current =>
        {
            var prior = current.Usage;
            checked
            {
                return current with
                {
                    Usage = new(prior.InputTokens + usage.InputTokens, prior.OutputTokens + usage.OutputTokens,
                        prior.CachedTokens + usage.CachedTokens),
                    Requests = current.Requests + 1
                };
            }
        }, usage);
    }

    internal bool RequestSideJobStop(SideJobLease lease) => ChangeSideJob(lease, current =>
        current.Status == SideJobStatus.Running ? current with { Status = SideJobStatus.Stopping } : null);

    internal bool IsSideJobActive(SideJobLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        try
        {
            return lease.Check(this, prior => Read(tx => SideState(tx, lease, prior) == SideJobStatus.Running));
        }
        catch (ObjectDisposedException) { return false; }
    }

    private SideJobStatus? SideState(SqliteTransaction tx, SideJobLease lease, SideJobReceipt prior)
    {
        using var select = Command(tx, """
            SELECT j.status FROM side_jobs j JOIN sessions s ON s.id=j.session_id
            WHERE j.id=$job AND j.session_id=$id AND j.api=$api AND j.owner=$owner AND j.ticket=$ticket
                AND j.finished IS NULL AND (s.archived=0 OR j.status=1) AND s.profile=$profile
                AND EXISTS(SELECT 1 FROM api_managed WHERE session_id=$id)=$api
            """, ("job", prior.Id), ("id", prior.SessionId), ("api", lease.Api), ("owner", _workerOwner),
            ("ticket", lease.Ticket), ("profile", Profile));
        return select.ExecuteScalar() is long status ? (SideJobStatus)status : null;
    }

    internal bool FinishSideJob(SideJobLease lease, SideJobStatus status, string? summary = null,
        IEnumerable<string>? knownSecrets = null, bool retainExecution = false)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (status is < SideJobStatus.Completed or > SideJobStatus.Incomplete)
            throw new ArgumentOutOfRangeException(nameof(status));
        // Redact outside the writer transaction. The stop check below is authoritative even
        // when the user requests cancellation during a long scan of the final response.
        string? report = !lease.Api && status == SideJobStatus.Completed
            ? WorkerSummary.Clean(summary, knownSecrets, privateFinding: true) : null;
        return ChangeSideJob(lease, current =>
        {
            var result = current.Status == SideJobStatus.Stopping ? SideJobStatus.Cancelled : status;
            return current with
            {
                Status = result, Summary = result == SideJobStatus.Completed ? report : null,
                FinishedAt = new DateTimeOffset(Math.Max(current.StartedAt.UtcTicks, DateTimeOffset.UtcNow.UtcTicks), TimeSpan.Zero)
            };
        }, retainExecution: retainExecution);
    }

    private bool ChangeSideJob(SideJobLease lease, Func<SideJobReceipt, SideJobReceipt?> change, TokenUsage? delta = null,
        bool retainExecution = false)
    {
        ArgumentNullException.ThrowIfNull(lease);
        return lease.Change(this, prior =>
        {
            return Write<SideJobReceipt?>(tx =>
            {
                var id = prior.SessionId;
                // Archiving from another window revokes a job even if the chat was restored
                // before the next poll. Settle against the latest state under the writer lock.
                if (SideState(tx, lease, prior) is not { } state ||
                    change(prior with { Status = state }) is not { } next) return null;
                // Order by commit, independent of clock resolution or a backwards clock change.
                using var update = Command(tx, """
                    UPDATE side_jobs SET status=$status,summary=$summary,finished=$finished,
                        seq=CASE WHEN $finished IS NULL THEN seq ELSE (SELECT max(seq)+1 FROM side_jobs) END,
                        input_tokens=$input,output_tokens=$output,cached_tokens=$cached,requests=$requests,
                        owner=CASE WHEN $finished IS NULL THEN owner END,
                        ticket=CASE WHEN $finished IS NULL THEN ticket END
                    WHERE id=$job AND session_id=$id AND api=$api AND owner=$owner AND ticket=$ticket
                        AND status=$prior AND requests=$before AND finished IS NULL
                        AND EXISTS(SELECT 1 FROM sessions WHERE id=$id AND profile=$profile)
                        AND EXISTS(SELECT 1 FROM api_managed WHERE session_id=$id)=$api
                    """, ("status", (int)next.Status), ("summary", next.Summary), ("finished", next.FinishedAt?.UtcTicks),
                    ("input", next.Usage.InputTokens), ("output", next.Usage.OutputTokens), ("cached", next.Usage.CachedTokens),
                    ("requests", next.Requests), ("job", lease.Id), ("id", id), ("api", lease.Api), ("owner", _workerOwner),
                    ("ticket", lease.Ticket), ("prior", (int)state), ("before", prior.Requests), ("profile", Profile));
                if (update.ExecuteNonQuery() != 1) return null;
                if (delta != null)
                {
                    using var usage = Command(tx, """
                        UPDATE sessions SET input_tokens=input_tokens+$input,output_tokens=output_tokens+$output
                        WHERE id=$id AND profile=$profile
                        """, ("id", id), ("profile", Profile), ("input", delta.InputTokens), ("output", delta.OutputTokens));
                    if (usage.ExecuteNonQuery() != 1) throw Missing();
                    RecordUsage(tx, id, DateOnly.FromDateTime(DateTime.UtcNow), prior.Model == WithheldModel ? null : prior.Model,
                        delta.InputTokens, delta.OutputTokens, delta.CachedTokens, 1);
                }
                if (next.FinishedAt != null)
                {
                    if (!retainExecution) DropSideExecution(tx, id, lease.Api, lease.Ticket);
                    TrimSideJobs(tx, id, lease.Api);
                }
                return next;
            });
        }, retainExecution);
    }
}
