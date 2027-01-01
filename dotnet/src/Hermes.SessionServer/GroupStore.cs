using System.Text;
using System.Text.Json;

namespace Hermes.SessionServer;

internal sealed record GroupMember(string Id, string Profile, string Handle, string DisplayName);
internal sealed record HostedRoom(string Id, string Name, GroupMember[] Members, double Created, double Updated,
    long Sequence, double? Disbanded);

public sealed partial class ApiSessionRegistry
{
    // All methods below run under Gate. Keep room history in the API owner's database,
    // never in a member's profile. An exact roster/provider set selects the visible namespace.
    internal void InitializeRooms(string scope)
    {
        using var schema = Command("""
            CREATE TABLE IF NOT EXISTS rooms(
                scope TEXT NOT NULL, id TEXT NOT NULL, name TEXT NOT NULL, members TEXT NOT NULL,
                created REAL NOT NULL, updated REAL NOT NULL, seq INTEGER NOT NULL DEFAULT 0, closed REAL,
                PRIMARY KEY(scope,id)
            );
            CREATE TABLE IF NOT EXISTS room_events(
                scope TEXT NOT NULL, room TEXT NOT NULL, seq INTEGER NOT NULL, kind TEXT NOT NULL,
                body TEXT NOT NULL, client_id TEXT, pending INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(scope,room,seq), UNIQUE(scope,room,client_id),
                FOREIGN KEY(scope,room) REFERENCES rooms(scope,id)
            );
            CREATE TABLE IF NOT EXISTS room_stops(
                scope TEXT NOT NULL, room TEXT NOT NULL, id TEXT NOT NULL, count INTEGER NOT NULL,
                PRIMARY KEY(scope,room,id), FOREIGN KEY(scope,room) REFERENCES rooms(scope,id)
            );
            """);
        schema.ExecuteNonQuery();
        // An interrupted process must never trigger another paid model call on restart.
        var abandoned = new List<(string Room, long Sequence)>();
        using (var pending = Command("SELECT room,seq FROM room_events WHERE scope=$scope AND pending=1", ("scope", scope)))
        using (var reader = pending.ExecuteReader())
            while (reader.Read()) abandoned.Add((reader.GetString(0), reader.GetInt64(1)));
        foreach (var (room, sequence) in abandoned)
            AddRoomEvent(scope, room, "turn.cancelled", new { reason = "owner_restarted", input_seq = sequence }, finish: sequence);
    }

    internal HostedRoom[] Rooms(string scope, bool includeDisbanded, long offset, long limit, string? id = null)
    {
        using var select = Command("""
            SELECT id,name,members,created,updated,seq,closed FROM rooms
            WHERE scope=$scope AND ($id IS NULL OR id=$id) AND ($include OR closed IS NULL)
            ORDER BY updated DESC,id LIMIT $limit OFFSET $offset
            """, ("scope", scope), ("id", id), ("include", includeDisbanded), ("offset", offset), ("limit", limit));
        using var rows = select.ExecuteReader();
        var result = new List<HostedRoom>();
        while (rows.Read())
            result.Add(new HostedRoom(rows.GetString(0), rows.GetString(1),
                JsonSerializer.Deserialize<GroupMember[]>(rows.GetString(2))!, rows.GetDouble(3), rows.GetDouble(4),
                rows.GetInt64(5), rows.IsDBNull(6) ? null : rows.GetDouble(6)));
        return result.ToArray();
    }

    internal void CreateRoom(string scope, string id, string name, GroupMember[] members)
    {
        using var insert = Command("""
            INSERT INTO rooms(scope,id,name,members,created,updated) VALUES($scope,$id,$name,$members,$now,$now)
            """, ("scope", scope), ("id", id), ("name", name), ("members", JsonSerializer.Serialize(members)),
            ("now", Wire.Seconds(DateTimeOffset.UtcNow)));
        insert.ExecuteNonQuery();
    }

    internal JsonElement? SentMessage(string scope, string room, string clientId)
    {
        using var select = Command("""
            SELECT body FROM room_events WHERE scope=$scope AND room=$room AND client_id=$client
            """, ("scope", scope), ("room", room), ("client", clientId));
        return select.ExecuteScalar() is string body ? JsonSerializer.Deserialize<JsonElement>(body) : null;
    }

    internal JsonElement AddRoomEvent(string scope, string room, string kind, object payload, object? actor = null,
        string? clientId = null, long? finish = null)
    {
        using var tx = _db.BeginTransaction();
        var now = Wire.Seconds(DateTimeOffset.UtcNow);
        using var advance = Command("""
            UPDATE rooms SET seq=seq+1,updated=$now,closed=CASE WHEN $close THEN $now ELSE closed END
            WHERE scope=$scope AND id=$room AND closed IS NULL RETURNING seq
            """, ("scope", scope), ("room", room), ("now", now), ("close", kind == "room.disbanded"));
        advance.Transaction = tx;
        if (advance.ExecuteScalar() is not long seq) throw new RpcFault("room_unavailable");
        var entry = JsonSerializer.SerializeToElement(new
        {
            room_id = room, seq, kind, event_id = Wire.Id(), created_at = now, payload,
            actor = actor ?? new { kind = "gateway", id = ProfileId }, authority_epoch = Epoch
        });
        using var insert = Command("""
            INSERT INTO room_events(scope,room,seq,kind,body,client_id,pending)
            VALUES($scope,$room,$seq,$kind,$body,$client,$pending)
            """, ("scope", scope), ("room", room), ("seq", seq), ("kind", kind), ("body", entry.GetRawText()),
            ("client", clientId), ("pending", clientId != null));
        insert.Transaction = tx;
        insert.ExecuteNonQuery();
        if (finish != null)
        {
            using var settle = Command("""
                UPDATE room_events SET pending=$status WHERE scope=$scope AND room=$room AND seq=$seq AND pending=1
                """, ("scope", scope), ("room", room), ("seq", finish), ("status", kind == "turn.cancelled" ? -1 : 0));
            settle.Transaction = tx;
            if (settle.ExecuteNonQuery() != 1) throw new RpcFault("stale_admission");
        }
        tx.Commit();
        return entry;
    }

    internal IReadOnlyList<JsonElement> RoomEvents(string scope, string room, long after, long limit, long? input = null)
    {
        // A provider sees only earlier settled messages and this request. A later queued
        // prompt, a cancelled message or a gateway status line never enters its context.
        using var select = Command(input == null ? """
            SELECT body FROM room_events WHERE scope=$scope AND room=$room AND seq>$after ORDER BY seq LIMIT $limit
            """ : """
            SELECT body FROM room_events WHERE scope=$scope AND room=$room AND seq>$after AND
                (kind='message.member' OR (kind='message.user' AND (pending=0 OR seq=$input)))
            ORDER BY seq DESC LIMIT $limit
            """, ("scope", scope), ("room", room), ("after", after), ("limit", limit), ("input", input));
        using var reader = select.ExecuteReader();
        var rows = new List<JsonElement>();
        var bytes = 0;
        while (reader.Read())
        {
            var json = reader.GetString(0);
            bytes += Encoding.UTF8.GetByteCount(json);
            if (bytes > 2 * 1024 * 1024) break;
            rows.Add(JsonSerializer.Deserialize<JsonElement>(json));
        }
        return rows;
    }

    internal long? PreviousStop(string scope, string room, string id)
    {
        using var read = Command("SELECT count FROM room_stops WHERE scope=$scope AND room=$room AND id=$id",
            ("scope", scope), ("room", room), ("id", id));
        return read.ExecuteScalar() as long?;
    }

    internal void RememberStop(string scope, string room, string id, long count)
    {
        using var insert = Command("INSERT INTO room_stops(scope,room,id,count) VALUES($scope,$room,$id,$count)",
            ("scope", scope), ("room", room), ("id", id), ("count", count));
        insert.ExecuteNonQuery();
    }
}
