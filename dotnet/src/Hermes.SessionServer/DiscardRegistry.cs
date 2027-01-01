using Hermes.Storage;
using Microsoft.Data.Sqlite;

namespace Hermes.SessionServer;

public sealed partial class ApiSessionRegistry
{
    internal const int MaximumLost = 64;

    internal bool HasUnresolved(string id, SqliteTransaction? tx = null)
    {
        using var select = Command("""
            SELECT 1 FROM admissions WHERE session_id=$id AND status IN ('started','unknown') LIMIT 1
            """, ("id", id));
        select.Transaction = tx;
        return select.ExecuteScalar() != null;
    }

    internal void RequireHttpDispatch(string id)
    {
        lock (Gate)
            if (HasUnresolved(id)) throw new InvalidOperationException("The chat has an unresolved gateway execution.");
    }

    // Include a stranded 'started' write if the worker has exited but its
    // uncertainty write failed. The authority filters out the actual live claims.
    internal Receipt[] Unsettled(string id)
    {
        using var select = Command("""
            SELECT id,submission_id,signature,seq,epoch,status,generation,
                (SELECT evidence FROM steer_evidence WHERE admission_id=admissions.id),outcome
            FROM admissions WHERE session_id=$id AND status IN ('started','unknown') ORDER BY seq LIMIT $limit
            """, ("id", id), ("limit", MaximumLost + QueueUsage.QueueCapacity + 2));
        using var row = select.ExecuteReader();
        var items = new List<Receipt>();
        while (row.Read())
            items.Add(new(id, row.GetString(0), row.GetString(1), row.GetString(2), row.GetInt64(3), row.GetInt64(4),
                row.GetString(5), row.IsDBNull(8) ? null : row.GetString(8), row.IsDBNull(6) ? null : row.GetInt64(6),
                row.IsDBNull(7) ? null : row.GetString(7)));
        return items.ToArray();
    }

    internal bool WasResolved(Receipt receipt)
    {
        using var select = Command("""
            SELECT 1 FROM resolved_admissions WHERE admission_id=$admission AND generation=$generation AND outcome=$outcome
            """, ("admission", receipt.AdmissionId), ("generation", receipt.Generation), ("outcome", receipt.Outcome));
        return select.ExecuteScalar() != null;
    }

    private sealed record Root(Receipt Parent, long Created, long Boundary, string PromptHash, long? Input);
    private sealed record Resolution(string Id, long Generation, Receipt[] Members, Root Root, long? Next,
        string Identity, Dictionary<long, string> Inputs);

    private Resolution PrepareResolution(string id, long generation, Receipt[] members)
    {
        var chat = Get(id) ?? throw new RpcFault("not_found");
        var meta = State(id);
        if (meta.Source is not ("cli" or "gui" or "tui" or "oneshot" or "api")) throw new RpcFault("permission_denied");
        if (chat.Archived) throw new RpcFault("session_archived");
        if (HttpActive(id) || _host.ChatInUse(id)) throw new RpcFault("session_busy");
        if (_host.Store.ApiWorkers(id, chat.Workspace).Any(worker => worker.Status == WorkerStatus.Running))
            throw new RpcFault("unknown_execution");
        if (members.Length is < 1 or > QueueUsage.QueueCapacity + 1 || generation <= 0 ||
            members.Any(m => m.SessionId != id || m.Generation != generation || m.Epoch != members[0].Epoch || m.Outcome != null ||
                m.Epoch <= 0 || m.Epoch > Epoch || m.Sequence <= 0))
            throw new RpcFault("unknown_execution");

        long? next = null;
        if (generation != meta.Generation)
        {
            // An older owner may have run a later generation. Without a trusted
            // *adjacent* WS start boundary, it might be an unrelated HTTP turn.
            if (generation > meta.Generation) throw new RpcFault("stale_generation");
            using var after = Command("""
                SELECT boundary FROM execution_roots WHERE session_id=$id AND generation=$generation AND created=$created
                """, ("id", id), ("generation", generation + 1), ("created", chat.CreatedAt.UtcTicks));
            next = after.ExecuteScalar() as long? ?? throw new RpcFault("unknown_execution");
        }

        Root root;
        bool legacy = false;
        using (var read = Command("""
            SELECT admission_id,created,boundary,prompt_hash FROM execution_roots
            WHERE session_id=$id AND generation=$generation
            """, ("id", id), ("generation", generation)))
        using (var row = read.ExecuteReader())
        {
            if (row.Read())
            {
                var parent = members.FirstOrDefault(m => m.AdmissionId == row.GetString(0)) ??
                    throw new RpcFault("unknown_execution");
                root = new(parent, row.GetInt64(1), row.GetInt64(2), row.GetString(3), Input(parent));
            }
            else
            {
                // Older builds stored no root or claim boundary. Only a single,
                // exactly indexed plain submission at the current tail can prove it.
                var parent = members[0];
                if (members.Length != 1 || next != null || Input(parent) is not long input || input <= 0)
                    throw new RpcFault("unknown_execution");
                legacy = true;
                root = new(parent, chat.CreatedAt.UtcTicks, input - 1, parent.Signature, input);
            }
        }

        using var saved = Command("""
            SELECT row_id,submission_id FROM input_rows WHERE session_id=$id AND row_id>$before
                AND ($end IS NULL OR row_id<=$end) ORDER BY row_id LIMIT 1025
            """, ("id", id), ("before", root.Boundary), ("end", next));
        using var rows = saved.ExecuteReader();
        var inputs = new Dictionary<long, string>();
        while (rows.Read())
            if (inputs.Count >= 1024 || !inputs.TryAdd(rows.GetInt64(0), rows.GetString(1)))
                throw new RpcFault("unknown_execution");
        if (root.Input != null && !inputs.ContainsKey(root.Input.Value) || legacy && inputs.Count != 1)
            throw new RpcFault("unknown_execution");
        var identity = Wire.Digest(new
        {
            ProfileId, id, generation, root.Parent.AdmissionId, root.Created, root.Boundary, root.PromptHash, root.Input, next,
            members = members.Select(m => new { m.AdmissionId, m.SubmissionId, m.Sequence, m.Epoch, m.Signature }),
            inputs
        });
        return new(id, generation, members, root, next, identity, inputs);

        long? Input(Receipt receipt)
        {
            using var index = Command("""
                SELECT row_id FROM input_rows WHERE session_id=$id AND submission_id=$submission LIMIT 2
                """, ("id", id), ("submission", receipt.SubmissionId));
            using var result = index.ExecuteReader();
            if (!result.Read()) return null;
            long sequence = result.GetInt64(0);
            if (result.Read()) throw new RpcFault("unknown_execution");
            return sequence;
        }
    }

    // The operator's first durable write closes the transcript and records the
    // exact group fingerprint there. An interrupted second write leaves *all*
    // admissions blocking dispatch. A retry or restart may only finish that write.
    internal ApiDiscardProof? ResolveGroup(string id, long generation, Receipt[] members, bool recoveryOnly = false)
    {
        var group = PrepareResolution(id, generation, members);
        var chat = Get(id) ?? throw new RpcFault("not_found");
        var proof = _host.Store.CloseApiExecution(id, chat.Workspace, group.Root.Created, generation, group.Identity,
            group.Root.Boundary, group.Next, group.Root.Input,
            message => Wire.Digest(new { text = message.Content, images = message.Attachments ?? [] }) == group.Root.PromptHash,
            group.Inputs, recoveryOnly);
        if (proof == null) return null;
        using var tx = _db.BeginTransaction();
        using var check = Command("""
            SELECT COUNT(*) FROM admissions WHERE session_id=$id AND generation=$generation AND status IN ('unknown','started')
            """, ("id", id), ("generation", generation));
        check.Transaction = tx;
        if ((long)check.ExecuteScalar()! != members.Length) throw new RpcFault("unknown_execution");
        foreach (var member in members)
        {
            bool steering = member.AdmissionId != group.Root.Parent.AdmissionId;
            bool stored = group.Inputs.ContainsValue(member.SubmissionId);
            string outcome = steering && !stored ? "interrupted" : proof.Outcome;
            using var settle = Command("""
                UPDATE admissions SET status='terminal',outcome=$outcome
                WHERE session_id=$id AND id=$admission AND seq=$sequence AND generation=$generation
                    AND epoch=$epoch AND status IN ('unknown','started') AND outcome IS NULL
                    AND signature=$signature AND submission_id=$submission
                """, ("id", id), ("admission", member.AdmissionId), ("sequence", member.Sequence),
                ("generation", generation), ("epoch", member.Epoch), ("outcome", outcome),
                ("signature", member.Signature), ("submission", member.SubmissionId));
            settle.Transaction = tx;
            if (settle.ExecuteNonQuery() != 1) throw new RpcFault("unknown_execution");
            using var ack = Command("""
                INSERT INTO resolved_admissions(admission_id,generation,proof,outcome) VALUES($admission,$generation,$proof,$outcome)
                """, ("admission", member.AdmissionId), ("generation", generation), ("proof", group.Identity), ("outcome", outcome));
            ack.Transaction = tx;
            ack.ExecuteNonQuery();
            if (!steering) continue;
            var evidence = !stored ? "unknown" : outcome == "completed" ? "consumed" : "needs_confirmation";
            using var save = Command("INSERT OR IGNORE INTO steer_evidence VALUES($id,$evidence)",
                ("id", member.AdmissionId), ("evidence", evidence));
            save.Transaction = tx;
            save.ExecuteNonQuery();
        }
        using var revise = Command("UPDATE api_sessions SET revision=revision+1 WHERE id=$id", ("id", id));
        revise.Transaction = tx;
        if (revise.ExecuteNonQuery() != 1) throw new RpcFault("unknown_execution");
        tx.Commit();
        return proof;
    }

    private void RecoverDiscards()
    {
        using var read = Command("""
            SELECT DISTINCT session_id FROM admissions WHERE status='unknown' AND generation>0 LIMIT 4096
            """);
        using var rows = read.ExecuteReader();
        var sessions = new List<string>();
        while (rows.Read()) sessions.Add(rows.GetString(0));
        rows.Close();
        foreach (var id in sessions)
        {
            var pending = Unsettled(id);
            if (pending.Length > MaximumLost) continue;
            foreach (var group in pending.Where(r => r.Generation > 0).GroupBy(r => r.Generation!.Value))
            {
                try { ResolveGroup(id, group.Key, group.ToArray(), recoveryOnly: true); }
                catch (Exception ex) when (ex is RpcFault or IOException or SqliteException or InvalidOperationException
                    or KeyNotFoundException or ArgumentException)
                {
                    // Unknown is durable and still blocks every dispatch path.
                }
            }
        }
    }
}
