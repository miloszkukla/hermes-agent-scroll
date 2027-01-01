using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.SessionServer;

internal sealed record QueueChange(string SessionId, string Request, string Signature, string Action,
    string[] Before, int Index, int Position, long Generation, bool Held)
{
    internal string[] Removed => Action switch
    {
        "clear" => Before,
        "edit" or "remove" => [Before[Index]],
        _ => []
    };

    internal void Apply<T>(List<T> rows, T? replacement) where T : class
    {
        switch (Action)
        {
            case "edit": rows[Index] = replacement!; break;
            case "remove": rows.RemoveAt(Index); break;
            case "clear": rows.Clear(); break;
            case "move":
                var row = rows[Index];
                rows.RemoveAt(Index);
                rows.Insert(Position, row);
                break;
        }
    }
}

internal sealed record QueueReplacement(string Submission, string Signature, byte[] Payload);

public sealed partial class ApiSessionRegistry
{
    // Keep the new receipt, the prior settlements, the held order and the retry
    // result in one commit. No input text or images belong in the edits ledger.
    internal (JsonElement Result, Receipt? Receipt) ChangeQueue(QueueChange change, QueueReplacement? edit)
    {
        var id = change.SessionId;
        using var tx = _db.BeginTransaction();
        var slots = new List<(string Admission, long Position)>();
        using (var read = Command("""
            SELECT a.id,h.position FROM admissions a LEFT JOIN held_inputs h
            ON h.session_id=a.session_id AND h.admission_id=a.id
            WHERE a.session_id=$session AND a.status='queued' ORDER BY h.position
            """, ("session", id)))
        {
            read.Transaction = tx;
            using var rows = read.ExecuteReader();
            while (rows.Read())
            {
                if (rows.IsDBNull(1) || slots.Count >= QueueUsage.QueueCapacity) throw new RpcFault("queue_changed");
                slots.Add((rows.GetString(0), rows.GetInt64(1)));
            }
        }
        if (!slots.Select(slot => slot.Admission).SequenceEqual(change.Before)) throw new RpcFault("queue_changed");
        Receipt? replacement = null;
        if (edit != null)
        {
            replacement = InsertAdmission(id, edit.Submission, edit.Signature, tx);
            using var swap = Command("""
                UPDATE held_inputs SET admission_id=$new,payload=$payload WHERE session_id=$session AND admission_id=$old
                """, ("new", replacement.AdmissionId), ("payload", edit.Payload),
                ("session", id), ("old", change.Before[change.Index]));
            swap.Transaction = tx;
            if (swap.ExecuteNonQuery() != 1) throw new RpcFault("queue_changed");
        }
        if (change.Action == "move" && change.Index != change.Position)
        {
            // Shift only the queued slots. Negative priority positions and the
            // reserved places of in-flight steering inputs must both survive.
            using var minimum = Command("SELECT MIN(position) FROM held_inputs WHERE session_id=$session", ("session", id));
            minimum.Transaction = tx;
            if (minimum.ExecuteScalar() is not long first || first == long.MinValue) throw new RpcFault("queue_changed");
            Move(change.Index, first - 1);
            var step = Math.Sign(change.Position - change.Index);
            for (int i = change.Index; i != change.Position; i += step)
                Move(i + step, slots[i].Position);
            Move(change.Index, slots[change.Position].Position);

            void Move(int index, long position)
            {
                using var shift = Command("""
                    UPDATE held_inputs SET position=$position WHERE session_id=$session AND admission_id=$admission
                    """, ("position", position), ("session", id), ("admission", slots[index].Admission));
                shift.Transaction = tx;
                if (shift.ExecuteNonQuery() != 1) throw new RpcFault("queue_changed");
            }
        }
        var removed = change.Removed;
        if (removed.Length > 0)
        {
            using var cancel = Command("""
                UPDATE admissions SET status='terminal',outcome='cancelled' WHERE session_id=$session
                AND status='queued' AND id IN (SELECT value FROM json_each($removed))
                """, ("session", id), ("removed", JsonSerializer.Serialize(removed)));
            cancel.Transaction = tx;
            if (cancel.ExecuteNonQuery() != removed.Length) throw new RpcFault("queue_changed");
        }
        var order = change.Before.ToList();
        change.Apply(order, replacement?.AdmissionId);
        var result = JsonSerializer.SerializeToElement(new
        {
            session_id = id, request_id = change.Request, action = change.Action,
            execution_generation = change.Generation, queue_held = change.Held,
            admission_ids = order, removed, receipt = replacement?.Wire(ProfileId)
        });
        using var remember = Command("""
            INSERT INTO edits(session_id,request_id,signature,result) VALUES($id,$request,$signature,$result)
            """, ("id", id), ("request", change.Request), ("signature", change.Signature), ("result", result.GetRawText()));
        remember.Transaction = tx;
        if (remember.ExecuteNonQuery() != 1) throw new RpcFault("queue_changed");
        tx.Commit();
        return (result, replacement);
    }
}
