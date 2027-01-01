using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.SessionServer;

/// <summary>Commit each admission and its queued input together before acknowledging the sender.</summary>
public sealed partial class ApiSessionRegistry
{
    internal (string Source, long Revision, long Generation) State(string id)
    {
        using var select = Command("SELECT source,revision,generation FROM api_sessions WHERE id=$id", ("id", id));
        using var row = select.ExecuteReader();
        if (!row.Read()) throw new RpcFault("not_found");
        return (row.GetString(0), row.GetInt64(1), row.GetInt64(2));
    }

    internal Receipt? Find(string sessionId, string? admissionId = null, string? submissionId = null)
    {
        using var select = Command("""
            SELECT id,submission_id,signature,seq,epoch,status,outcome,generation,
                   (SELECT evidence FROM steer_evidence WHERE admission_id=admissions.id)
            FROM admissions WHERE session_id=$session AND (id=$id OR submission_id=$submission)
            """, ("session", sessionId), ("id", admissionId), ("submission", submissionId));
        using var row = select.ExecuteReader();
        if (!row.Read()) return null;
        return new Receipt(sessionId, row.GetString(0), row.GetString(1), row.GetString(2), row.GetInt64(3),
            row.GetInt64(4), row.GetString(5), row.IsDBNull(6) ? null : row.GetString(6),
            row.IsDBNull(7) ? null : row.GetInt64(7), row.IsDBNull(8) ? null : row.GetString(8));
    }

    internal Receipt Accept(string sessionId, string submissionId, string signature, byte[] payload, string? replace)
    {
        using var transaction = _db.BeginTransaction();
        if (replace != null)
        {
            using var cancel = Command("""
                UPDATE admissions SET status='terminal',outcome='cancelled'
                WHERE id=$id AND session_id=$session AND status='queued'
                """, ("id", replace), ("session", sessionId));
            cancel.Transaction = transaction;
            if (cancel.ExecuteNonQuery() != 1) throw new RpcFault("admission_started");
        }
        var receipt = InsertAdmission(sessionId, submissionId, signature, transaction);
        SaveHeld(sessionId, receipt.AdmissionId, payload, transaction);
        transaction.Commit();
        return receipt;
    }

    Receipt InsertAdmission(string sessionId, string submissionId, string signature, SqliteTransaction transaction)
    {
        var admissionId = Guid.NewGuid().ToString("N");
        using var insert = Command("""
            INSERT INTO admissions(id,session_id,submission_id,signature,epoch,status)
            VALUES($id,$session,$submission,$signature,$epoch,'queued') RETURNING seq
            """, ("id", admissionId), ("session", sessionId), ("submission", submissionId),
            ("signature", signature), ("epoch", Epoch));
        insert.Transaction = transaction;
        var sequence = (long)insert.ExecuteScalar()!;
        return new Receipt(sessionId, admissionId, submissionId, signature, sequence, Epoch, "queued", null, null);
    }

    internal Receipt Start(Receipt receipt, string? promptHash = null)
    {
        var chat = Get(receipt.SessionId) ?? throw new RpcFault("not_found");
        var boundary = _host.Store.ApiExecutionHead(chat.Id, chat.Workspace);
        using var transaction = _db.BeginTransaction();
        if (HasUnresolved(receipt.SessionId, transaction)) throw new RpcFault("unknown_execution");
        using var advance = Command("""
            UPDATE api_sessions SET generation=generation+1 WHERE id=$session RETURNING generation
            """, ("session", receipt.SessionId));
        advance.Transaction = transaction;
        var generation = (long)advance.ExecuteScalar()!;
        using var update = Command("""
            UPDATE admissions SET status='started',generation=$generation
            WHERE id=$id AND session_id=$session AND epoch=$epoch AND status='queued'
            """, ("id", receipt.AdmissionId), ("session", receipt.SessionId), ("epoch", Epoch), ("generation", generation));
        update.Transaction = transaction;
        if (update.ExecuteNonQuery() != 1) throw new RpcFault("stale_admission");
        using var root = Command("""
            INSERT INTO execution_roots(session_id,generation,admission_id,created,boundary,prompt_hash)
            VALUES($id,$generation,$admission,$created,$boundary,$hash)
            """, ("id", receipt.SessionId), ("generation", generation), ("admission", receipt.AdmissionId),
            ("created", chat.CreatedAt.UtcTicks), ("boundary", boundary), ("hash", promptHash ?? receipt.Signature));
        root.Transaction = transaction;
        root.ExecuteNonQuery();
        transaction.Commit();
        return receipt with { Status = "started", Generation = generation };
    }

    internal Receipt Transfer(Receipt receipt, long? generation, SqliteTransaction? transaction = null)
    {
        var status = generation.HasValue ? "started" : "queued";
        using var change = Command("""
            UPDATE admissions SET status=$status,generation=$generation WHERE id=$id AND status=$previous
            """, ("id", receipt.AdmissionId), ("generation", generation), ("status", status), ("previous", receipt.Status));
        change.Transaction = transaction;
        if (change.ExecuteNonQuery() != 1) throw new RpcFault("stale_admission");
        return receipt with { Status = status, Generation = generation };
    }

    internal Receipt Settle(Receipt receipt, string outcome, SqliteTransaction? transaction = null)
    {
        using var settle = Command("""
            UPDATE admissions SET status='terminal',outcome=$outcome WHERE id=$id AND status IN ('started','queued')
            """, ("id", receipt.AdmissionId), ("outcome", outcome));
        settle.Transaction = transaction;
        if (settle.ExecuteNonQuery() != 1) throw new RpcFault("stale_admission");
        return receipt with { Status = "terminal", Outcome = outcome };
    }

    internal void FinishTurn(Receipt active, string outcome, IReadOnlyList<TransferResult> transfers)
    {
        using var transaction = _db.BeginTransaction();
        Settle(active, outcome, transaction);
        foreach (var transfer in transfers)
        {
            if (transfer.Outcome == null)
                Transfer(transfer.Receipt, null, transaction);
            else
                Settle(transfer.Receipt, transfer.Outcome, transaction);
            if (transfer.Evidence == null) continue;
            using var save = Command("INSERT INTO steer_evidence VALUES($id,$evidence)",
                ("id", transfer.Receipt.AdmissionId), ("evidence", transfer.Evidence));
            save.Transaction = transaction;
            save.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    internal void MarkUncertain(string id)
    {
        using var update = Command("UPDATE admissions SET status='unknown' WHERE session_id=$id AND status='started'", ("id", id));
        update.ExecuteNonQuery();
    }

    internal void RecordInput(string id, long row, string submission)
    {
        using var insert = Command("INSERT INTO input_rows VALUES($id,$row,$submission)",
            ("id", id), ("row", row), ("submission", submission));
        insert.ExecuteNonQuery();
    }

    internal Dictionary<long, string> InputRows(string id, IEnumerable<long>? page = null)
    {
        using var select = page == null
            ? Command("SELECT row_id,submission_id FROM input_rows WHERE session_id=$id", ("id", id))
            : Command("""
                SELECT row_id,submission_id FROM input_rows
                WHERE session_id=$id AND row_id IN (SELECT value FROM json_each($page))
                """, ("id", id), ("page", JsonSerializer.Serialize(page)));
        using var rows = select.ExecuteReader();
        var inputs = new Dictionary<long, string>();
        while (rows.Read()) inputs.Add(rows.GetInt64(0), rows.GetString(1));
        return inputs;
    }

    internal JsonElement? PreviousEdit(string id, string request, string signature)
    {
        using var select = Command("""
            SELECT signature,result FROM edits WHERE session_id=$id AND request_id=$request
            """, ("id", id), ("request", request));
        using var row = select.ExecuteReader();
        if (!row.Read()) return null;
        if (row.GetString(0) != signature) throw new RpcFault("request_conflict");
        if (row.IsDBNull(1)) throw new RpcFault("outcome_unknown");
        return JsonSerializer.Deserialize<JsonElement>(row.GetString(1));
    }

    internal void RememberEdit(string id, string request, string signature)
    {
        // Record intent before crossing into the transcript store. A crash in between
        // the two SQLite commits must not silently duplicate a branch on a retry.
        using var start = Command("""
            INSERT INTO edits(session_id,request_id,signature) VALUES($id,$request,$signature)
            """, ("id", id), ("request", request), ("signature", signature));
        start.ExecuteNonQuery();
    }

    internal void FinishEdit(string id, string request, long revision, JsonElement result)
    {
        using var transaction = _db.BeginTransaction();
        using var update = Command("""
            UPDATE api_sessions SET revision=$revision WHERE id=$id;
            UPDATE edits SET result=$result WHERE session_id=$id AND request_id=$request;
            """, ("id", id), ("request", request), ("revision", revision), ("result", result.GetRawText()));
        update.Transaction = transaction;
        update.ExecuteNonQuery();
        transaction.Commit();
    }

    // Admission of a child correction changes no parent revision. Retain the answer,
    // never the correction text. An uncommitted outcome remains unknown after a crash.
    internal void FinishWorkerSteer(string id, string request, string status)
    {
        using var update = Command("""
            UPDATE edits SET result=$result WHERE session_id=$id AND request_id=$request AND result IS NULL
            """, ("id", id), ("request", request), ("result", JsonSerializer.Serialize(new { status })));
        if (update.ExecuteNonQuery() != 1) throw new RpcFault("outcome_unknown");
    }
}

internal sealed record TransferResult(Receipt Receipt, string? Outcome, string? Evidence);

internal sealed record Receipt(string SessionId, string AdmissionId, string SubmissionId, string Signature,
    long Sequence, long Epoch, string Status, string? Outcome, long? Generation, string? Evidence = null)
{
    internal Dictionary<string, object?> Wire(string profileId, string? pendingText = null)
    {
        var result = new Dictionary<string, object?>
        {
            ["ref"] = new { profile_id = profileId, session_id = SessionId },
            ["admission_id"] = AdmissionId,
            ["sequence"] = Sequence,
            ["authority_epoch"] = Epoch,
            ["status"] = Status,
            ["outcome"] = Outcome,
            ["execution_generation"] = Generation
        };
        if (Evidence != null) result["steer_evidence"] = Evidence;
        if (pendingText != null)
        {
            result["input_id"] = SubmissionId;
            result["text"] = pendingText;
        }
        return result;
    }
}
