using System.Text;
using System.Text.Json;

namespace Hermes.Gateway;

/// <summary>A fresh read of the owner's unresolved admissions. Select exactly one execution group.</summary>
public sealed class GatewayDiscardSnapshot
{
    internal GatewayDiscardSnapshot(DiscardMount mount, JsonElement data, GatewayPending[] pending)
    {
        Mount = mount;
        ExecutionGeneration = data.Number("execution_generation");
        QueueHeld = data.Flag("queue_held");
        Pending = Freeze(pending);
        Unknown = Array.AsReadOnly(Pending.Where(p => p.Status == "unknown").ToArray());
        Waiting = Array.AsReadOnly(Pending.Where(p => p.Status == "queued").ToArray());
        Rows = data.Get("pending").Clone();
        Revision = data.Long("revision");
        Sequence = data.Long("last_sequence");
    }

    static IReadOnlyList<GatewayPending> Freeze(IEnumerable<GatewayPending> rows) =>
        Array.AsReadOnly(rows.Select(p => p with { Controls = Array.AsReadOnly(p.Controls.ToArray()) }).ToArray());

    int _selected;
    internal DiscardMount Mount { get; }
    internal JsonElement Rows { get; }
    internal IReadOnlyList<GatewayPending> Pending { get; }
    internal long? Revision { get; }
    internal long? Sequence { get; }
    public string SessionId => Mount.Owner.SessionId;
    public long OwnerEpoch => Mount.Owner.AuthorityEpoch!.Value;
    public long ExecutionGeneration { get; }
    public IReadOnlyList<GatewayPending> Unknown { get; }
    public IReadOnlyList<GatewayPending> Waiting { get; }
    public bool QueueHeld { get; }

    public GatewayDiscardReview Review(string admissionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(admissionId);
        var selected = Unknown.SingleOrDefault(p => p.AdmissionId == admissionId) ??
            throw new ArgumentException("Choose the full ID of an unknown admission in this session.", nameof(admissionId));
        if (Interlocked.Exchange(ref _selected, 1) != 0) throw GatewayDiscardWire.Stale();
        return new(this, selected);
    }
}

/// <summary>Show Details in full and obtain a fresh decision before resolving this group.</summary>
public sealed class GatewayDiscardReview
{
    internal GatewayDiscardReview(GatewayDiscardSnapshot snapshot, GatewayPending selected)
    {
        Snapshot = snapshot;
        Selected = selected;
        Group = Array.AsReadOnly(snapshot.Unknown.Where(p => p.ExecutionGeneration == ExecutionGeneration).ToArray());
        var details = new StringBuilder()
            .AppendLine($"Session {SessionId} · owner epoch {snapshot.OwnerEpoch}")
            .AppendLine($"Selected admission {AdmissionId}")
            .AppendLine($"Resolve every unknown admission in execution generation {ExecutionGeneration} ({Group.Count})");
        foreach (var member in Group) details.AppendLine($"  {member.AdmissionId}");
        details.AppendLine($"Waiting admissions ({Waiting.Count}) · queue currently {(QueueHeld ? "held" : "not held")}");
        foreach (var member in Waiting) details.AppendLine($"  {member.AdmissionId}");
        Details = details
            .AppendLine("The owner may commit a captured result or mark the lost execution interrupted.")
            .AppendLine("This does not replay inputs, undo side effects or stop an external process.")
            .Append("Waiting and newly received work may start immediately, including work added after this review.")
            .ToString();
    }

    internal int Used;
    internal GatewayDiscardSnapshot Snapshot { get; }
    internal GatewayPending Selected { get; }
    public string SessionId => Snapshot.SessionId;
    public string AdmissionId => Selected.AdmissionId;
    public long ExecutionGeneration => Selected.ExecutionGeneration!.Value;
    public IReadOnlyList<GatewayPending> Group { get; }
    public IReadOnlyList<GatewayPending> Waiting => Snapshot.Waiting;
    public bool QueueHeld => Snapshot.QueueHeld;
    public string Details { get; }
}

/// <summary>The request may have settled. Check the original owner again before any new decision.</summary>
public sealed class GatewayDiscardUncertainException : IOException
{
    internal GatewayDiscardUncertainException(GatewayDiscardReview review)
        : base("The discard outcome is unknown. Refresh the original session and reconcile pending work. Do not retry automatically.")
    {
        SessionId = review.SessionId;
        AdmissionId = review.AdmissionId;
    }

    public string SessionId { get; }
    public string AdmissionId { get; }
}

internal sealed record DiscardMount(GatewayRewindOwner Owner, object Viewer, object Connection, object Mount, object Version,
    object WriteFence, string Subscription, string ReplayEpoch, string? Source);
