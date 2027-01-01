using System.Text.Json;

namespace Hermes.SessionServer;

internal sealed partial class SessionAuthority
{
    object QueueSnapshot(Viewer viewer, JsonElement p)
    {
        p.Allow("profile", "session_id");
        var id = p.Require("session_id");
        var state = Mounted(viewer, id);
        var source = _registry.State(id).Source;
        return new
        {
            session_id = id, stored_session_id = id, profile_id = ProfileId, source, execution_generation = state.Generation,
            instance_id = InstanceId, authority_epoch = Epoch, subscription_id = state.Subscriptions[viewer],
            queue_held = state.Held, running = Running(id), active_admission_id = state.Current?.Receipt.AdmissionId,
            pending = Pending(state, source, out var complete), pending_complete = complete
        };
    }

    static string[] Reviewed(JsonElement p, string key = "expected_admission_ids", int limit = QueueUsage.QueueCapacity)
    {
        var field = p.Get(key);
        if (field.ValueKind != JsonValueKind.Array || field.GetArrayLength() > limit)
            throw new RpcFault("invalid_params");
        var ids = new List<string>();
        foreach (var item in field.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 256 } id ||
                string.IsNullOrWhiteSpace(id) || ids.Contains(id)) throw new RpcFault("invalid_params");
            ids.Add(id);
        }
        return ids.ToArray();
    }

    static void CheckTurn(LiveSession state, JsonElement p)
    {
        if (p.Number("execution_generation") != state.Generation ||
            p.TryGetProperty("active_admission_id", out _) && p.Text("active_admission_id") != state.Current?.Receipt.AdmissionId)
            throw new RpcFault("generation_conflict");
        if (p.TryGetProperty("expected_queue_held", out _) && p.Flag("expected_queue_held") != state.Held)
            throw new RpcFault("queue_changed");
    }

    static IEnumerable<Turn> Waiting(LiveSession state) => state.Pending.Where(t => t.Receipt.Status == "queued");

    // Older clients have no order fence. Never infer one from the latest state.
    static void CheckReviewed(LiveSession state, JsonElement p)
    {
        if (!p.TryGetProperty("expected_admission_ids", out _))
        {
            if (p.TryGetProperty("execution_generation", out _) || p.TryGetProperty("active_admission_id", out _) ||
                p.TryGetProperty("expected_queue_held", out _))
                CheckTurn(state, p);
            return;
        }
        CheckTurn(state, p);
        if (!Reviewed(p).SequenceEqual(Waiting(state).Select(t => t.Receipt.AdmissionId)))
            throw new RpcFault("queue_changed");
    }

    object UpdateQueue(Viewer viewer, JsonElement p)
    {
        var id = p.Require("session_id");
        var state = Mounted(viewer, id);
        var action = p.Require("action");
        string[] fields = ["profile", "session_id", "request_id", "action", "expected_admission_ids",
            "execution_generation", "active_admission_id", "expected_queue_held"];
        p.Allow(action switch
        {
            "edit" => [.. fields, "admission_id", "submission_id", "text"],
            "move" => [.. fields, "admission_id", "position"],
            "remove" => [.. fields, "admission_id"],
            "clear" => fields,
            _ => throw new RpcFault("invalid_params")
        });
        var request = p.Require("request_id");
        var expected = Reviewed(p);
        var generation = p.Number("execution_generation");
        var active = p.Text("active_admission_id");
        bool? held = p.TryGetProperty("expected_queue_held", out _) ? p.Flag("expected_queue_held") : null;
        var target = action == "clear" ? null : p.Require("admission_id");
        var position = action == "move" ? p.Number("position") : 0;
        var submission = action == "edit" ? p.Require("submission_id") : null;
        var text = action == "edit" ? p.Require("text", 256 * 1024) : null;
        int index = Array.IndexOf(expected, target);
        if (expected.Length == 0 || position >= expected.Length || (target != null && index < 0))
            throw new RpcFault("invalid_params");
        var source = _registry.State(id).Source;
        if (source is not ("cli" or "gui" or "tui") &&
            !((source is "api" or "oneshot") && (action is "remove" or "clear")))
            throw new RpcFault("unsupported_control");
        var signature = Wire.Digest(new { queue_change = id, action, expected, generation, active, held, target, position, submission, text });
        if (_registry.PreviousEdit(id, request, signature) is { } prior) return prior;
        CheckTurn(state, p);
        var waiting = Waiting(state).ToList();
        if (!expected.SequenceEqual(waiting.Select(t => t.Receipt.AdmissionId))) throw new RpcFault("queue_changed");
        if (Find(id).Archived) throw new RpcFault("session_archived");
        if (action is "edit" or "move")
        {
            RequireKnown(state);
            RequireDispatch();
        }

        QueueReplacement? edit = null;
        int textBytes = 0;
        if (text != null)
        {
            if (_registry.Find(id, submissionId: submission) != null) throw new RpcFault("admission_conflict");
            var old = waiting[index];
            var images = old.Images;
            (var payload, textBytes) = PrepareInput(state, new HeldInput(text, images), old);
            edit = new QueueReplacement(submission!, Wire.Digest(new { text, images, replace = target }), payload);
        }

        int removed = action == "clear" ? waiting.Count : action == "remove" ? 1 : 0;
        var change = new QueueChange(id, request, signature, action, expected, index, (int)position,
            generation, state.Held && state.Pending.Count != removed);
        var (result, receipt) = _registry.ChangeQueue(change, edit);
        if (removed > 0)
        {
            var cancelled = change.Removed;
            state.Pending.RemoveAll(t => cancelled.Contains(t.Receipt.AdmissionId));
            if (state.Pending.Count == 0) state.Hold = QueueHold.None;
        }
        else
        {
            var replacement = receipt == null ? null : new Turn(receipt, text!, waiting[index].Images, textBytes, edit!.Payload.Length);
            change.Apply(waiting, replacement);
            int next = 0;
            for (int i = 0; i < state.Pending.Count; i++)
                if (state.Pending[i].Receipt.Status == "queued") state.Pending[i] = waiting[next++];
        }
        PublishPending(state);
        foreach (var admission in change.Removed) QueueSettled(state, admission, "cancelled");
        return result;
    }
}
