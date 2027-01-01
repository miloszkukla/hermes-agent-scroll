using System.Text.Json;
using Hermes.Storage;
using Microsoft.Data.Sqlite;

namespace Hermes.SessionServer;

internal sealed partial class SessionAuthority
{
    Receipt[] Lost(LiveSession state) =>
        _registry.Unsettled(state.Id).Select(Observed).Where(item => item.Status == "unknown").ToArray();

    void RequireKnown(LiveSession state)
    {
        if (Lost(state).Length != 0) throw new RpcFault("unknown_execution");
    }

    static bool Complete(LiveSession state, Receipt[] lost) =>
        lost.Length <= ApiSessionRegistry.MaximumLost && lost.All(r => r.Generation is > 0 && r.Generation <= state.Generation &&
            r.Outcome == null && r.Epoch > 0 && r.Sequence > 0) &&
        lost.GroupBy(r => r.Generation).All(group => group.Count() <= QueueUsage.QueueCapacity + 1 &&
            group.All(member => member.Epoch == group.First().Epoch));

    object ResolveUnknown(Viewer viewer, JsonElement p)
    {
        p.Allow("profile", "session_id", "admission_id", "execution_generation", "expected_authority_epoch",
            "subscription_id", "expected_unknown_admission_ids", "expected_admission_ids", "expected_queue_held",
            "expected_session_generation");
        var state = Mounted(viewer, p.Require("session_id"));
        var generation = p.Number("execution_generation");
        if (generation <= 0) throw new RpcFault("invalid_params");
        var reviewed = p.EnumerateObject().Any(item => item.Name.StartsWith("expected_", StringComparison.Ordinal) ||
            item.Name == "subscription_id");
        if (reviewed && (p.Number("expected_authority_epoch") != Epoch ||
            p.Require("subscription_id") != state.Subscriptions[viewer]))
            throw new RpcFault("not_attached");
        var receipt = Lookup(state.Id, p.Require("admission_id"));
        if (receipt.Generation != generation) throw new RpcFault("stale_generation");
        if (receipt.Status == "terminal" && _registry.WasResolved(receipt)) return receipt.Wire(ProfileId);
        if (Running(state.Id) || state.Question != null) throw new RpcFault("session_busy");
        if (receipt.Status != "unknown" || _registry.State(state.Id).Generation != state.Generation)
            throw new RpcFault("stale_generation");
        var lost = Lost(state);
        if (!Complete(state, lost)) throw new RpcFault("unknown_execution");
        var members = lost.Where(r => r.Generation == generation).ToArray();
        if (!members.Contains(receipt)) throw new RpcFault("stale_generation");
        if (reviewed)
        {
            if (p.Number("expected_session_generation") != state.Generation ||
                !Reviewed(p, "expected_unknown_admission_ids", QueueUsage.QueueCapacity + 1)
                    .SequenceEqual(members.Select(r => r.AdmissionId)))
                throw new RpcFault("stale_generation");
            if (p.Flag("expected_queue_held") != state.Held ||
                !Reviewed(p).SequenceEqual(Waiting(state).Select(turn => turn.Receipt.AdmissionId)))
                throw new RpcFault("queue_changed");
        }

        ApiDiscardProof proof;
        try
        {
            proof = _registry.ResolveGroup(state.Id, generation, members) ?? throw new RpcFault("outcome_unknown");
        }
        catch (Exception problem) when (problem is SqliteException or IOException)
        {
            throw new RpcFault("outcome_unknown");
        }
        catch (Exception problem) when (problem is InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            throw new RpcFault("unknown_execution");
        }

        Emit(state, "session.updated", new
        {
            session_id = state.Id, operation = "resolve_unknown", revision = _registry.State(state.Id).Revision,
            execution_generation = state.Generation,
            interrupted_row_id = proof.Outcome == "interrupted" && proof.First > 0 ? proof.First : (long?)null
        });
        // Resolution never resumes a held or recovered queue. Even an unheld
        // successor must still pass the ordinary pause and uncertainty checks.
        StartNext(state);
        PublishPending(state);
        return Lookup(state.Id, receipt.AdmissionId).Wire(ProfileId);
    }
}
