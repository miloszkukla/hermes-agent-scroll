using System.Runtime.CompilerServices;
using Hermes.Context;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    private sealed record MixturePlan(MixtureSnapshot Review, string? Workspace, string? Model, SessionRoute Route,
        MixtureDestination[] Targets, long Revision);
    private sealed record MixtureRun(MixturePlan Plan, long Created, long Revision);
    private sealed record MixtureCall(MixtureLease Lease, MixtureRun Run, int Index, DateTimeOffset Started);

    // Database IDs are public receipt references, never capabilities. A different
    // client cannot acquire a reviewed prompt, settle a call or finish a run by ID.
    private readonly ConditionalWeakTable<MixtureSnapshot, MixturePlan> _mixtureReviews = new();
    private readonly ConditionalWeakTable<MixtureLease, MixtureRun> _mixtureRuns = new();
    private readonly ConditionalWeakTable<MixtureRequest, MixtureCall> _mixtureCalls = new();

    private static InvalidOperationException MixtureChanged() =>
        new("The selected conversation or request changed. Review the mixture again.");

    internal static void CheckParticipant(MixtureDestination target)
    {
        if (target is not { Route: { Id.Length: 64, Origin.Length: > 0 and <= 2048 }, Model.Length: > 0 and <= 256 } ||
            !target.Route.Id.All(char.IsAsciiHexDigit) ||
            !Uri.TryCreate(target.Route.Origin, UriKind.Absolute, out var address) ||
            !(address.Scheme == "https" || address.Scheme == "http" && address.IsLoopback) ||
            address.UserInfo.Length != 0 || address.GetLeftPart(UriPartial.Authority) != target.Route.Origin ||
            SecretRedactor.Redact(target.Route.Origin) != target.Route.Origin ||
            target.Model.IndexOfAny(['?', '#', '@', '=', '\\']) >= 0 ||
            target.Model.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || char.IsSurrogate(c) ||
                char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ||
            SecretRedactor.Redact(target.Model) != target.Model)
            throw new ArgumentException("Expected a provider identity, authority and printable model ID without credentials.");
    }

    private static long MixtureRevision(SqliteTransaction tx, string id)
    {
        using var select = Command(tx, "SELECT revision FROM mixture_revisions WHERE session_id=$id", ("id", id));
        return (long?)select.ExecuteScalar() ?? 0;
    }

    // Only the literal prompt is eligible for these provider calls. No transcripts,
    // draft payloads, workspace files, tool results or instructions are projected.
    internal MixtureSnapshot ReadMixture(string? sessionId, string? workspace, string? model,
        SessionRoute route, string prompt, IReadOnlyList<MixtureDestination> destinations,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(destinations);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        if (prompt.Length > 4000 || SideText.GetByteCount(prompt) > 8192 || prompt.Contains('\0'))
            throw new ArgumentException("Use a mixture prompt up to 4,000 characters and 8 KiB.");
        var targets = destinations.Take(5).ToArray();
        if (targets.Length is not (3 or 4))
            throw new ArgumentException("Choose two or three advisors and one aggregator.");
        foreach (var target in targets) CheckParticipant(target);
        if (targets[..^1].Select(t => t.Model).Distinct(StringComparer.OrdinalIgnoreCase).Count() != targets.Length - 1)
            throw new ArgumentException("Choose distinct advisor model IDs.");
        return ReadTranscript(token, tx =>
        {
            SessionInfo? session = null;
            long revision = 0;
            if (sessionId != null)
            {
                session = MixtureParent(tx, sessionId, route);
                if (workspace != null && workspace != session.Workspace || model != null && model != session.Model)
                    throw MixtureChanged();
                revision = MixtureRevision(tx, sessionId);
            }
            else ArgumentException.ThrowIfNullOrWhiteSpace(model);
            var review = new MixtureSnapshot(sessionId ?? Guid.NewGuid().ToString("N"), session, route, prompt);
            _mixtureReviews.Add(review, new(review, workspace, model, route, targets, revision));
            return review;
        });
    }

    private SessionInfo MixtureParent(SqliteTransaction tx, string id, SessionRoute expected)
    {
        var (session, route) = SideDestination(tx, id, false, null);
        if (session.Archived || route != expected) throw MixtureChanged();
        QueueOrder(tx, id, []);
        using var tail = Command(tx, """
            SELECT role FROM messages WHERE session_id=$id AND visible=1 ORDER BY id DESC LIMIT 1
            """, ("id", id));
        if (tail.ExecuteScalar() is string role && role != "assistant")
            throw new InvalidOperationException("Finish or rewind the previous turn before starting a mixture.");
        CheckBranchBoundary(tx, id, null);
        return session;
    }

    internal MixtureLease StartMixture(MixtureSnapshot snapshot, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!_mixtureReviews.TryGetValue(snapshot, out var plan) || !_mixtureReviews.Remove(snapshot))
            throw MixtureChanged();
        token.ThrowIfCancellationRequested();
        return Write(tx =>
        {
            token.ThrowIfCancellationRequested();
            string id = snapshot.SessionId;
            SessionInfo session;
            if (snapshot.Session == null)
            {
                session = InsertSession(tx, "New chat", plan.Workspace, plan.Model, reservedId: id);
                Bind(tx, id, plan.Route);
            }
            else
            {
                session = MixtureParent(tx, id, plan.Route);
                if (session != snapshot.Session || MixtureRevision(tx, id) != plan.Revision) throw MixtureChanged();
            }

            var lease = new MixtureLease(id);
            using var insert = Command(tx, """
                INSERT INTO mixture_runs(id,session_id,advisors,started) VALUES($run,$id,$count,$now)
                """, ("run", lease.Id), ("id", id), ("count", plan.Targets.Length - 1), ("now", DateTimeOffset.UtcNow.UtcTicks));
            insert.ExecuteNonQuery();
            token.ThrowIfCancellationRequested();
            _mixtureRuns.Add(lease, new(plan, session.CreatedAt.UtcTicks, MixtureRevision(tx, id)));
            return lease;
        });
    }

    private MixtureRun ActiveMixture(SqliteTransaction tx, MixtureLease lease)
    {
        if (!_mixtureRuns.TryGetValue(lease, out var run)) throw MixtureChanged();
        string id = lease.SessionId;
        using var current = Command(tx, """
            SELECT 1 FROM mixture_runs WHERE id=$run AND session_id=$id AND status=0
            """, ("run", lease.Id), ("id", id));
        if (current.ExecuteScalar() == null || MixtureRevision(tx, id) != run.Revision ||
            MixtureParent(tx, id, run.Plan.Route).CreatedAt.UtcTicks != run.Created)
            throw MixtureChanged();
        return run;
    }

    internal void CheckMixture(MixtureLease lease) => Read(tx => ActiveMixture(tx, lease));
}
