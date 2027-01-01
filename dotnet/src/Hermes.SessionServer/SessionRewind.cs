using System.Text.Json;
using Hermes.Storage;
using Microsoft.Data.Sqlite;

namespace Hermes.SessionServer;

internal sealed partial class SessionAuthority
{
    object Rewind(LiveSession state, JsonElement p, JsonElement payload, string request)
    {
        p.Allow("profile", "session_id", "request_id", "operation", "payload", "expected_revision", "expected_generation");
        payload.Allow("target_message_id", "preserve_compaction_handoff");
        var target = payload.Number("target_message_id");
        if (target == 0) throw new RpcFault("invalid_params");
        // Native compaction handoffs are separate, hidden rows. They always survive
        // a rewind to an active user turn, even when the optional flag is absent.
        var preserve = payload.Flag("preserve_compaction_handoff", false);
        var revision = p.Number("expected_revision");
        var generation = p.Number("expected_generation");
        if (revision == long.MaxValue || generation == long.MaxValue) throw new RpcFault("invalid_params");
        var id = state.Id;
        var signature = Wire.Digest(new { rewind = id, request, target, revision, generation, preserve });
        var chat = Find(id);
        if (chat.Archived) throw new RpcFault("session_archived");
        var workspace = chat.Workspace;

        // Mount, profile and workspace checks precede replay. Current fences and
        // occupancy only apply to new edits, never to a lost reply.
        var previous = _registry.PreviousEdit(id, request, signature);
        ApiRewindReceipt receipt;
        if (previous is { } saved)
            receipt = _registry.ReplayRewind(id, workspace, saved, target);
        else
        {
            var meta = _registry.State(id);
            if (revision != meta.Revision) throw new RpcFault("revision_conflict");
            if (generation != meta.Generation || generation != state.Generation) throw new RpcFault("generation_conflict");
            if (Running(id) || state.Pending.Count != 0 || state.Question != null) throw new RpcFault("session_busy");
            var intent = new RewindIntent(id, request, Wire.Id(), target, revision, generation);
            try { receipt = _registry.ApplyRewind(intent, workspace, signature); }
            catch (SqliteException) { throw new RpcFault("outcome_unknown"); }
            StopSide(id);
            state.Generation = generation + 1;
            state.Answered = null;
            state.History.Clear();
            state.HistorySize = 0;
            state.ReplayEpoch = Wire.Id();
            Emit(state, "session.updated", new
            {
                session_id = id, operation = "rewind", revision = revision + 1, execution_generation = generation + 1,
                rewound_count = receipt.RewoundCount, new_head_id = receipt.NewHeadId, replacement_message_id = (long?)null
            });
        }
        return new
        {
            session_id = id, operation = "rewind", revision = revision + 1, execution_generation = generation + 1,
            rewound_count = receipt.RewoundCount, new_head_id = receipt.NewHeadId, replacement_message_id = (long?)null,
            target_message = new { id = target, role = "user", content = receipt.Content }
        };
    }
}

internal sealed record RewindIntent(string Id, string Request, string Nonce, long Target, long Revision, long Generation);

public sealed partial class ApiSessionRegistry
{
    // The registry and transcript have independent SQLite commits. Keep a session
    // unavailable if the owner cannot establish which side of a commit it reached.
    readonly HashSet<string> _blockedRewinds = [];

    internal bool RewoundSince(string id, long revision)
    {
        using var select = Command("SELECT 1 FROM rewind_edits WHERE session_id=$id AND revision>=$revision LIMIT 1",
            ("id", id), ("revision", revision));
        return select.ExecuteScalar() != null;
    }

    internal ApiRewindReceipt ReplayRewind(string id, string? workspace, JsonElement saved, long target)
    {
        var receipt = _host.Store.ApiRewindResult(id, workspace, saved.Require("operation_id"));
        return receipt?.TargetMessageId == target ? receipt : throw new RpcFault("outcome_unknown");
    }

    internal ApiRewindReceipt ApplyRewind(RewindIntent edit, string? workspace, string signature)
    {
        using var busy = Command("""
            SELECT status FROM admissions WHERE session_id=$id AND status IN ('queued','started','unknown')
            ORDER BY status='unknown' DESC LIMIT 1
            """, ("id", edit.Id));
        if (busy.ExecuteScalar() is string status)
            throw new RpcFault(status == "unknown" ? "unknown_execution" : "session_busy");
        _blockedRewinds.Add(edit.Id);
        using (var tx = _db.BeginTransaction())
        {
            using var start = Command("""
                INSERT INTO edits(session_id,request_id,signature) VALUES($id,$request,$signature);
                INSERT INTO rewind_edits(operation_id,session_id,request_id,target_id,revision,generation)
                VALUES($nonce,$id,$request,$target,$revision,$generation);
                """, ("id", edit.Id), ("request", edit.Request), ("signature", signature), ("nonce", edit.Nonce),
                ("target", edit.Target), ("revision", edit.Revision), ("generation", edit.Generation));
            start.Transaction = tx;
            start.ExecuteNonQuery();
            tx.Commit();
        }
        ApiRewindReceipt receipt;
        try
        {
            receipt = _host.RewindApiChat(edit.Id, workspace, edit.Target, edit.Nonce);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or SqliteException)
        {
            // A failed call can have committed before reporting an error. Never
            // free its request ID or start another turn until this is ruled out.
            if (_host.Store.ApiRewindResult(edit.Id, workspace, edit.Nonce) != null)
                throw new RpcFault("outcome_unknown");
            AbandonRewind(edit);
            throw new RpcFault(ex is IOException or SqliteException ? "session_busy" : "invalid_params");
        }
        FinishRewind(edit, receipt);
        return receipt;
    }

    void AbandonRewind(RewindIntent edit)
    {
        using var remove = Command("DELETE FROM edits WHERE session_id=$id AND request_id=$request AND result IS NULL",
            ("id", edit.Id), ("request", edit.Request));
        if (remove.ExecuteNonQuery() != 1) throw new RpcFault("outcome_unknown");
        _blockedRewinds.Remove(edit.Id);
    }

    void FinishRewind(RewindIntent edit, ApiRewindReceipt receipt)
    {
        if (receipt.TargetMessageId != edit.Target) throw new RpcFault("outcome_unknown");
        using var tx = _db.BeginTransaction();
        using var update = Command("""
            UPDATE api_sessions SET revision=revision+1,generation=generation+1
            WHERE id=$id AND revision=$revision AND generation=$generation
            """, ("id", edit.Id), ("revision", edit.Revision), ("generation", edit.Generation));
        update.Transaction = tx;
        if (update.ExecuteNonQuery() != 1) throw new RpcFault("outcome_unknown");
        // Retire display links, keeping the original submission IDs and receipts
        // in admissions so a lost acknowledgement cannot retrigger provider work.
        using var retire = Command("DELETE FROM input_rows WHERE session_id=$id AND row_id>=$target",
            ("id", edit.Id), ("target", edit.Target));
        retire.Transaction = tx;
        retire.ExecuteNonQuery();
        // Only a pointer goes in the registry. The original prompt belongs to
        // the transcript's protected audit and is never part of a broadcast.
        using var save = Command("""
            UPDATE edits SET result=$result WHERE session_id=$id AND request_id=$request AND result IS NULL
            """, ("id", edit.Id), ("request", edit.Request),
            ("result", JsonSerializer.Serialize(new { operation = "rewind", operation_id = edit.Nonce })));
        save.Transaction = tx;
        if (save.ExecuteNonQuery() != 1) throw new RpcFault("outcome_unknown");
        tx.Commit();
        _blockedRewinds.Remove(edit.Id);
    }

    void RecoverRewinds()
    {
        var pending = new List<RewindIntent>();
        using var query = Command("""
            SELECT r.session_id,r.request_id,r.operation_id,r.target_id,r.revision,r.generation
            FROM rewind_edits r JOIN edits e USING(session_id,request_id) WHERE e.result IS NULL
            """);
        using (var rows = query.ExecuteReader())
            while (rows.Read())
                pending.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2),
                    rows.GetInt64(3), rows.GetInt64(4), rows.GetInt64(5)));
        foreach (var edit in pending)
        {
            var chat = Get(edit.Id);
            _blockedRewinds.Add(edit.Id);
            if (chat == null || chat.Archived) continue;
            var meta = State(edit.Id);
            if (meta.Revision != edit.Revision || meta.Generation != edit.Generation ||
                !Guid.TryParseExact(edit.Nonce, "N", out var nonce) || nonce == Guid.Empty) continue;
            // A restart never repeats a transcript edit, even if a peer disconnected
            // just after the intent was recorded. Only the authenticated retry may run it.
            var receipt = _host.Store.ApiRewindResult(edit.Id, chat.Workspace, edit.Nonce);
            if (receipt == null) AbandonRewind(edit);
            else if (receipt.TargetMessageId == edit.Target) FinishRewind(edit, receipt);
        }
    }
}
