using System.Text.Json;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.SessionServer;

internal sealed record HeldInput(string Text, ChatAttachment[] Images)
{
    internal byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(this);
}

internal readonly record struct QueueUsage(long Bytes, long Count)
{
    internal const int InputBudget = 64 * 1024 * 1024;
    internal const int QueueCapacity = 12;
    internal const int TotalCapacity = 256 * QueueCapacity;

    internal bool Fits(int sessionCount, int size, int? replacedSize) =>
        (replacedSize.HasValue || (sessionCount < QueueCapacity && Count < TotalCapacity)) &&
        Bytes - replacedSize.GetValueOrDefault() + size <= InputBudget;
}

public sealed partial class ApiSessionRegistry
{
    internal QueueUsage UnmountedBudget(Func<string, bool> mounted)
    {
        using var select = Command("SELECT session_id,SUM(length(payload)),COUNT(*) FROM held_inputs GROUP BY session_id");
        using var groups = select.ExecuteReader();
        long bytes = 0, count = 0;
        while (groups.Read())
        {
            if (mounted(groups.GetString(0))) continue;
            bytes += groups.GetInt64(1);
            count += groups.GetInt64(2);
        }
        return new(bytes, count);
    }

    void SaveHeld(string id, string admission, byte[] payload, SqliteTransaction transaction)
    {
        using var save = Command("""
            INSERT INTO held_inputs(admission_id,session_id,position,payload)
            SELECT $admission,$session,COALESCE(MAX(position),-1)+1,$payload
            FROM held_inputs WHERE session_id=$session
            """, ("admission", admission), ("session", id), ("payload", payload));
        save.Transaction = transaction;
        save.ExecuteNonQuery();
    }

    internal void Prioritize(string id, string admission)
    {
        using var change = Command("""
            UPDATE held_inputs SET position=(SELECT MIN(position)-1 FROM held_inputs WHERE session_id=$id)
            WHERE session_id=$id AND admission_id=$admission
            """, ("id", id), ("admission", admission));
        if (change.ExecuteNonQuery() != 1) throw new RpcFault("stale_admission");
    }

    internal IEnumerable<(string Admission, HeldInput Input, int Size)> RestoreHeld(string id)
    {
        using var select = Command("""
            SELECT h.admission_id,h.payload FROM held_inputs AS h
            JOIN admissions AS a ON a.id=h.admission_id AND a.session_id=h.session_id
            WHERE h.session_id=$session AND a.status='queued' ORDER BY h.position
            """, ("session", id));
        using var rows = select.ExecuteReader();
        while (rows.Read())
        {
            var data = (byte[])rows.GetValue(1);
            var input = JsonSerializer.Deserialize<HeldInput>(data, Wire.Json) ?? throw new InvalidDataException();
            yield return (rows.GetString(0), input, data.Length);
        }
    }
}
