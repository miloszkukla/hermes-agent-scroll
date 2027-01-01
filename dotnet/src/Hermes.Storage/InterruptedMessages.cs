using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    // This inert provenance is portable. No session authority, approval, prompt
    // body or executable receipt is part of the marker.
    private static void InterruptedSchema(SqliteTransaction tx)
    {
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS interrupted_messages (
                message_id INTEGER PRIMARY KEY REFERENCES messages(id) ON DELETE CASCADE,
                first_row INTEGER NOT NULL CHECK(first_row IN (0,1))
            ) STRICT;
            CREATE TRIGGER IF NOT EXISTS interrupted_insert BEFORE INSERT ON interrupted_messages
            WHEN NOT EXISTS(SELECT 1 FROM messages WHERE id=new.message_id AND visible=1 AND active=0
                AND summary_for IS NULL AND (new.first_row=0 OR role='user')) BEGIN
                SELECT RAISE(ABORT,'An interrupted message must be inactive.');
            END;
            CREATE TRIGGER IF NOT EXISTS interrupted_protect BEFORE UPDATE OF active,visible,role,summary_for ON messages
            WHEN (new.active<>0 OR new.visible<>1 OR new.summary_for IS NOT NULL OR new.role<>old.role)
                AND EXISTS(SELECT 1 FROM interrupted_messages WHERE message_id=old.id) BEGIN
                SELECT RAISE(ABORT,'An interrupted message cannot enter model context.');
            END;
            """);
        schema.ExecuteNonQuery();
        using var unsafeRow = Command(tx, """
            SELECT 1 FROM interrupted_messages i LEFT JOIN messages m ON m.id=i.message_id
            WHERE m.id IS NULL OR m.active<>0 OR m.visible<>1 OR m.summary_for IS NOT NULL
                OR (i.first_row=1 AND m.role<>'user') LIMIT 1
            """);
        if (unsafeRow.ExecuteScalar() != null)
            throw new InvalidDataException("A stored interruption has an inconsistent transcript boundary.");
    }

    private static Dictionary<long, bool> Interruptions(SqliteTransaction tx, string id, IEnumerable<long>? page = null)
    {
        using var read = Command(tx, """
            SELECT m.id,i.first_row FROM messages m JOIN interrupted_messages i ON i.message_id=m.id
            WHERE m.session_id=$id AND ($page IS NULL OR m.id IN (SELECT value FROM json_each($page)))
            """, ("id", id), ("page", page == null ? null : JsonSerializer.Serialize(page)));
        using var rows = read.ExecuteReader();
        var result = new Dictionary<long, bool>();
        while (rows.Read()) result.Add(rows.GetInt64(0), rows.GetBoolean(1));
        return result;
    }

    internal HashSet<long> InterruptedRows(string id, IEnumerable<long>? page = null) => Read(tx =>
    {
        Require(tx, id);
        return Interruptions(tx, id, page).Where(row => row.Value).Select(row => row.Key).ToHashSet();
    });

    // Both branch projections preserve the visible prefix in order. Hidden
    // summaries can change places and must never acquire a marker by coincidence.
    private static void CopyInterruptedMessages(SqliteTransaction tx, string id, string copy)
    {
        using var any = Command(tx, """
            SELECT 1 FROM messages m JOIN interrupted_messages i ON i.message_id=m.id WHERE m.session_id=$id LIMIT 1
            """, ("id", id));
        if (any.ExecuteScalar() == null) return;
        using var mark = Command(tx, """
            WITH transcript AS MATERIALIZED (
                SELECT session_id,id,row_number() OVER (PARTITION BY session_id ORDER BY id) AS ordinal
                FROM messages WHERE session_id IN ($id,$copy) AND visible=1
            )
            INSERT INTO interrupted_messages(message_id,first_row)
            SELECT child.id,i.first_row FROM transcript parent JOIN transcript child USING(ordinal)
            JOIN interrupted_messages i ON i.message_id=parent.id
            WHERE parent.session_id=$id AND child.session_id=$copy
            """, ("id", id), ("copy", copy));
        mark.ExecuteNonQuery();
    }

    private static bool? ImportInterruption(JsonElement row)
    {
        var flag = Field(row, "_hermes_dotnet_interruption");
        if (flag.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (flag.ValueKind != JsonValueKind.String || flag.GetString() is not ("start" or "continued") ||
            Field(row, "active").ValueKind != JsonValueKind.False || Field(row, "compacted").ValueKind != JsonValueKind.True ||
            Flag(row, "_compressed_summary") || String(row, "display_kind") == "hidden" ||
            String(row, "role") is not ("user" or "assistant" or "tool") ||
            flag.GetString() == "start" && String(row, "role") != "user")
            throw new InvalidDataException("Expected an inactive interrupted transcript row.");
        return flag.GetString() == "start";
    }
}
