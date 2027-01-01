using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed record LiveBoundary(string SessionId, string? Workspace, string? Model, SessionRoute? Route,
    DateTimeOffset CreatedAt, long LastSequence, bool Queued, bool Automatic);

public sealed partial class SessionStore
{
    // Match the connection's original file, never a new file now occupying its path.
    internal DatabaseIdentity LiveDatabase(string path, string profile) =>
        _databasePath == path && Profile == profile ? _identity : throw Missing();

    // A single short read per refresh. Never project a draft, queue text, title or message body.
    internal LiveBoundary ReadLiveBoundary(string id) => Read(tx => ReadLiveBoundary(tx, id) ?? throw Missing());

    private LiveBoundary? ReadLiveBoundary(SqliteTransaction tx, string id)
    {
        using var select = Command(tx, """
            SELECT s.workspace,s.model,r.destination,r.origin,s.created,
                COALESCE((SELECT id FROM messages WHERE session_id=s.id AND visible=1 ORDER BY id DESC LIMIT 1),0),
                EXISTS(SELECT 1 FROM queued_inputs WHERE session_id=s.id),
                EXISTS(SELECT 1 FROM session_goals WHERE session_id=s.id AND status=1)
                    OR EXISTS(SELECT 1 FROM session_loops WHERE session_id=s.id AND status=1)
            FROM sessions s LEFT JOIN session_routes r ON r.session_id=s.id
            WHERE s.id=$id AND s.profile=$profile AND s.archived=0
                AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id)
                AND COALESCE(octet_length(s.workspace),0)<=32768 AND COALESCE(octet_length(s.model),0)<=4096
                AND COALESCE(octet_length(r.destination),0)<=4096 AND COALESCE(octet_length(r.origin),0)<=8192
            """, ("id", id), ("profile", Profile));
        using var row = select.ExecuteReader();
        if (!row.Read()) return null;
        return new LiveBoundary(id, Text(row, 0), Text(row, 1),
            row.IsDBNull(2) ? null : new(row.GetString(2), row.GetString(3)), Utc(row.GetInt64(4)),
            row.GetInt64(5), row.GetBoolean(6), row.GetBoolean(7));
    }
}
