using System.Text.Json;

namespace Hermes.SessionServer;

internal sealed partial class SessionAuthority
{
    Receipt Lookup(string sessionId, string admission) =>
        Observed(_registry.Find(sessionId, admission) ?? throw new RpcFault("not_found"));

    Receipt Observed(Receipt receipt)
    {
        if (receipt.Status != "started") return receipt;
        var active = _sessions.GetValueOrDefault(receipt.SessionId)?.Current;
        if (active?.Receipt.AdmissionId == receipt.AdmissionId ||
            active?.Corrections.Any(c => c.Source?.Receipt.AdmissionId == receipt.AdmissionId) == true)
            return receipt;
        // The worker is gone but even the fallback write could have failed.
        return receipt with { Status = "unknown", Outcome = null };
    }

    static string[] Controls(Turn turn, string source)
    {
        if (turn.Receipt.Status != "queued" || source is not ("cli" or "gui" or "tui")) return [];
        if (turn.Images.Length > 0) return ["send_next"];
        var text = turn.Text.TrimStart();
        if (text.StartsWith('/') && !text.Split((char[]?)null, 2)[0].AsSpan(1).Contains('/'))
            return ["replace", "send_next"];
        return ["steer", "replace", "send_next"];
    }

    Turn Queued(LiveSession state, Receipt receipt, string control)
    {
        var turn = state.Pending.Find(t => t.Receipt.AdmissionId == receipt.AdmissionId);
        if (turn == null || receipt.Status != "queued") throw new RpcFault("admission_started");
        if (!Controls(turn, _registry.State(state.Id).Source).Contains(control)) throw new RpcFault("unsupported_control");
        return turn;
    }

    object SteerQueued(Viewer viewer, JsonElement p)
    {
        p.Allow("profile", "session_id", "admission_id", "execution_generation", "active_admission_id", "expected_admission_ids", "expected_queue_held");
        var state = Mounted(viewer, p.Require("session_id"));
        CheckReviewed(state, p);
        var receipt = Lookup(state.Id, p.Require("admission_id"));
        if (receipt.Outcome == "steered" ||
            state.Current?.Corrections.Any(c => c.Source?.Receipt.AdmissionId == receipt.AdmissionId) == true)
            return receipt.Wire(ProfileId);
        RequireKnown(state);
        RequireDispatch();
        var turn = Queued(state, receipt, "steer");
        if (state.Current is not { } active) throw new RpcFault("session_idle");
        if (active.Cancel!.IsCancellationRequested || active.StoredResponse != null) throw new RpcFault("steer_unavailable");

        // Fence the transfer to the live claim before submitting. Its place in the
        // FIFO stays reserved until the worker knows whether a row was saved.
        turn.Receipt = _registry.Transfer(receipt, state.Generation);
        if (!active.Steering!.TrySubmit(turn.Text, out var committed))
        {
            turn.Receipt = _registry.Transfer(turn.Receipt, null);
            throw new RpcFault("steer_unavailable");
        }
        active.Corrections.Add(new Correction(receipt.SubmissionId, committed, turn));
        PublishPending(state);
        return turn.Receipt.Wire(ProfileId);
    }

    object SendNext(Viewer viewer, JsonElement p)
    {
        p.Allow("profile", "session_id", "admission_id", "execution_generation", "active_admission_id", "expected_admission_ids", "expected_queue_held");
        var state = Mounted(viewer, p.Require("session_id"));
        CheckReviewed(state, p);
        var receipt = Lookup(state.Id, p.Require("admission_id"));
        if (receipt.Status == "started") return receipt.Wire(ProfileId);
        RequireKnown(state);
        RequireDispatch();
        var turn = Queued(state, receipt, "send_next");
        EnsureCapacity(state);
        _registry.Prioritize(state.Id, receipt.AdmissionId);
        state.Hold = QueueHold.None;
        state.Pending.Remove(turn);
        state.Pending.Insert(0, turn);
        if (state.Current?.Cancel is { } cancel) _ = cancel.CancelAsync();
        StartNext(state);
        PublishPending(state);
        return turn.Receipt.Wire(ProfileId);
    }

    void EnsureCapacity(LiveSession state)
    {
        if (state.Current == null && _workers.Count >= 32) throw new RpcFault("queue_full");
    }

    static TransferResult Result(Correction correction, string outcome)
    {
        var receipt = correction.Source!.Receipt;
        if (!correction.Committed.IsCompletedSuccessfully) return new(receipt, "interrupted", "unknown");
        if (correction.Row == null) return new(receipt, null, null);
        if (outcome == "completed" && correction.Answered) return new(receipt, "steered", null);
        return new(receipt, "interrupted", correction.Answered ? "consumed" : "needs_confirmation");
    }

    TransferResult[] FinishTurn(LiveSession state, Turn turn, string outcome)
    {
        var transfers = turn.Corrections.Where(c => c.Source != null).Select(c => Result(c, outcome)).ToArray();
        _registry.FinishTurn(turn.Receipt, outcome, transfers);
        foreach (var transfer in transfers)
        {
            var input = state.Pending.First(t => t.Receipt.AdmissionId == transfer.Receipt.AdmissionId);
            if (transfer.Outcome == null)
                input.Receipt = input.Receipt with { Status = "queued", Generation = null };
            else
                state.Pending.Remove(input);
        }
        if (state.Pending.Count == 0) state.Hold = QueueHold.None;
        foreach (var correction in turn.Corrections.Where(c => c.Source == null && c.Row == null))
            Emit(state, "status.update", new
            {
                kind = "status", submission_id = correction.Submission,
                text = "The turn ended before the correction was saved. Check the conversation before sending again."
            });
        return transfers;
    }

    void QueueSettled(LiveSession state, string admissionId, string outcome) =>
        Emit(state, "message.complete", new { text = "", content = "", admission_id = admissionId, outcome }, admissionId);

    List<Dictionary<string, object?>> Pending(LiveSession state, string source, out bool complete)
    {
        var pending = new List<Dictionary<string, object?>>();
        var lost = Lost(state);
        complete = Complete(state, lost);
        foreach (var receipt in lost.Take(ApiSessionRegistry.MaximumLost))
        {
            var row = receipt.Wire(ProfileId, "");
            row["controls"] = Array.Empty<string>();
            row["attachment_count"] = 0;
            row["steering"] = false;
            pending.Add(row);
        }
        if (state.Current != null)
        {
            var current = state.Current.Receipt.Wire(ProfileId, state.Current.Text);
            current["attachment_count"] = state.Current.Images.Length;
            current["controls"] = Array.Empty<string>();
            current["steering"] = false;
            pending.Add(current);
        }
        foreach (var turn in state.Pending)
        {
            var row = turn.Receipt.Wire(ProfileId, turn.Text);
            row["controls"] = Controls(turn, source);
            row["attachment_count"] = turn.Images.Length;
            row["steering"] = turn.Receipt.Status == "started";
            pending.Add(row);
        }
        return pending;
    }

    void PublishPending(LiveSession state)
    {
        var meta = _registry.State(state.Id);
        Emit(state, "session.info", new
        {
            stored_session_id = state.Id, pending = Pending(state, meta.Source, out var complete),
            pending_complete = complete, authority_epoch = Epoch,
            queue_held = state.Held, desktop_protocol = Wire.Protocol, running = Running(state.Id),
            turn_started_at = state.Current == null ? (double?)null : Wire.Seconds(state.Current.Started),
            execution_generation = state.Generation, revision = meta.Revision
        });
    }
}
