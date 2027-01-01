using System.Collections.Immutable;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    private const string LibraryScope = """
        l.profile=$profile AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=l.session_id)
        AND ((l.retained=0 AND EXISTS(SELECT 1 FROM sessions WHERE id=l.session_id AND profile=$profile))
          OR (l.retained=1 AND NOT EXISTS(SELECT 1 FROM sessions WHERE id=l.session_id)))
        """;

    private const string LibraryColumns = """
        CASE WHEN octet_length(l.id)=32 THEN l.id ELSE '' END,
        CASE WHEN octet_length(l.area)<=6 THEN l.area ELSE '' END,
        CASE WHEN octet_length(l.session_id)=32 THEN l.session_id ELSE '' END,
        CASE WHEN octet_length(l.origin)<=6 THEN l.origin ELSE '' END,
        l.status,l.created,l.updated,coalesce(octet_length(l.payload),0)
        """;

    internal IReadOnlyList<LibraryItem> LibraryItems(string? area = null, bool includeSettled = false)
    {
        if (area is not (null or "memory" or "skills")) throw new ArgumentOutOfRangeException(nameof(area));
        return ObserveLibrary<IReadOnlyList<LibraryItem>>(tx =>
        {
            using var select = Command(tx, $"""
                SELECT {LibraryColumns} FROM library_inbox l WHERE {LibraryScope}
                    AND ($area IS NULL OR l.area=$area) AND ($all=1 OR l.status<3)
                ORDER BY l.status>=3,CASE WHEN l.status<3 THEN l.seq END,l.updated DESC,l.seq DESC LIMIT $limit
                """, ("profile", Profile), ("area", area), ("all", includeSettled),
                ("limit", LibraryActiveLimit + LibraryHistory));
            using var row = select.ExecuteReader();
            var items = new List<LibraryItem>();
            while (row.Read()) items.Add(LibraryMetadata(row));
            return items.AsReadOnly();
        });
    }

    private static LibraryItem LibraryMetadata(SqliteDataReader row)
    {
        string id = row.GetString(0), area = row.GetString(1), session = row.GetString(2), origin = row.GetString(3);
        long state = row.GetInt64(4), created = row.GetInt64(5), updated = row.GetInt64(6);
        if (!ValidSideId(id) || !ValidSideId(session) || area is not ("memory" or "skills") ||
            origin is not ("chat" or "learn" or "review") || state is < 0 or > 6 ||
            created < 0 || updated < created || updated > DateTimeOffset.MaxValue.UtcTicks)
            throw new InvalidDataException("A library entry has invalid metadata.");
        return new(id, area, session, origin, (LibraryStatus)state, Utc(created), Utc(updated), row.GetInt32(7));
    }

    internal LibraryReview? ReadLibraryItem(string id) =>
        ValidSideId(id) ? ObserveLibrary(tx => ReadLibraryItem(tx, id)) : null;

    private LibraryReview? ReadLibraryItem(SqliteTransaction tx, string id)
    {
        // Even a malformed or externally enlarged blob must stay below the read budget.
        using var select = Command(tx, $"""
            SELECT {LibraryColumns},
                CASE WHEN l.status<3 AND octet_length(l.payload) BETWEEN 1 AND $max THEN l.payload END,
                CASE WHEN octet_length(l.checksum)=32 THEN l.checksum END,
                coalesce((SELECT revision FROM selection_revisions WHERE session_id=l.session_id),0)
            FROM library_inbox l WHERE {LibraryScope} AND l.id=$id
            """, ("profile", Profile), ("id", id), ("max", LibraryPayload.Maximum));
        using var row = select.ExecuteReader();
        if (!row.Read()) return null;

        var item = LibraryMetadata(row);
        var mode = LibraryModeFor(tx, item.Area);
        long revision = row.GetInt64(10);
        if (item.Status >= LibraryStatus.Applied) return new(item, mode, revision, [], "", false);

        var bytes = row.IsDBNull(8) ? [] : row.GetFieldValue<byte[]>(8);
        var saved = row.IsDBNull(9) ? [] : row.GetFieldValue<byte[]>(9);
        var checksum = LibraryPayload.Checksum(Profile, item, bytes);
        bool corrupt = !checksum.AsSpan().SequenceEqual(saved) || !LibraryPayload.Valid(item.Area, bytes);
        return new(item, mode, revision, corrupt ? [] : ImmutableArray.CreateRange(bytes),
            Convert.ToHexString(checksum) + Convert.ToHexString(saved), corrupt);
    }

    private T ObserveLibrary<T>(Func<SqliteTransaction, T> select)
    {
        // Only acquire SQLite's writer lock when a claim appears to have been abandoned.
        // Recheck under that lock in case the publisher just committed its receipt.
        var snapshot = ReadLifetimes(tx => LostLibraryClaims(tx).Count == 0 ? (true, select(tx)) : (false, default!));
        if (snapshot.Item1) return snapshot.Item2;
        return Write(tx =>
        {
            foreach (string id in LostLibraryClaims(tx))
            {
                using var recover = Command(tx, """
                    UPDATE library_inbox SET status=2,ticket=NULL,updated=max(updated+1,$now)
                    WHERE profile=$profile AND id=$id AND status=1
                    """, ("profile", Profile), ("id", id), ("now", DateTimeOffset.UtcNow.UtcTicks));
                recover.ExecuteNonQuery();
            }
            return select(tx);
        });
    }

    private List<string> LostLibraryClaims(SqliteTransaction tx)
    {
        using var check = Command(tx, $"""
            SELECT l.id,CASE WHEN octet_length(l.ticket)=32 THEN l.ticket END
            FROM library_inbox l WHERE {LibraryScope} AND l.status=1 AND octet_length(l.id)=32 LIMIT $max
            """, ("profile", Profile), ("max", LibraryActiveLimit));
        using var rows = check.ExecuteReader();
        var dead = new List<string>();
        while (rows.Read())
            if (Text(rows, 1) is { } ticket && !LifetimeActive(tx, ticket, MarkerKind.Library))
                dead.Add(rows.GetString(0));
        return dead;
    }
}
