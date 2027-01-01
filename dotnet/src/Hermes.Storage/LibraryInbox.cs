using System.Collections.Immutable;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed record LibraryMode(SessionStore Owner, string Area, bool Enabled, long Revision);

internal enum LibraryStatus { Pending, Applying, Interrupted, Applied, Rejected, Conflict, Dismissed }

internal sealed record LibraryItem(string Id, string Area, string SessionId, string Origin, LibraryStatus Status,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int Bytes);

internal sealed class LibraryReview(LibraryItem item, LibraryMode mode, long revision, ImmutableArray<byte> payload,
    string fingerprint, bool corrupt)
{
    internal LibraryItem Item { get; } = item;
    internal ImmutableArray<byte> Payload { get; } = payload;
    internal bool Corrupt { get; } = corrupt;
    private LibraryMode Mode { get; } = mode;
    private long Revision { get; } = revision;
    private string Fingerprint { get; } = fingerprint;

    internal bool Matches(LibraryReview current) => Mode == current.Mode && Revision == current.Revision &&
        Item == current.Item && Corrupt == current.Corrupt && Fingerprint == current.Fingerprint &&
        Payload.AsSpan().SequenceEqual(current.Payload.AsSpan());
}

// The handle belongs to the file operation. Closing a window or its database handle must
// not let another client dismiss an in-flight write while the publisher is still alive.
internal sealed class LibraryClaim(SessionStore owner, LibraryItem item, ImmutableArray<byte> payload,
    string ticket, LifetimeLease lifetime) : IDisposable
{
    private readonly Lock _gate = new();
    private LifetimeLease? _lifetime = lifetime;
    internal LibraryItem Item { get; } = item;
    internal ImmutableArray<byte> Payload { get; } = payload;

    internal LibraryItem Finish(SessionStore source, Func<string, LibraryItem> commit)
    {
        lock (_gate)
        {
            if (_lifetime == null || !ReferenceEquals(source, owner))
                throw new InvalidOperationException("The library claim is no longer available to this client.");
            var result = commit(ticket);
            Dispose();
            return result;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _lifetime?.Dispose();
            _lifetime = null;
        }
    }
}

public sealed partial class SessionStore
{
    private const int LibraryActiveLimit = 64, LibraryByteLimit = 16 * 1024 * 1024, LibraryHistory = 100;

    private static void LibrarySchema(SqliteTransaction tx)
    {
        // A regular cascading FK could erase the only journal of a partly published write.
        // On deletion retain just those claims and interruptions until explicitly resolved.
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS library_modes (
                profile TEXT NOT NULL,
                area TEXT NOT NULL CHECK(area IN ('memory','skills')),
                enabled INTEGER NOT NULL CHECK(enabled IN (0,1)),
                revision INTEGER NOT NULL CHECK(revision>0),
                PRIMARY KEY(profile,area)
            ) STRICT, WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS library_inbox (
                seq INTEGER PRIMARY KEY AUTOINCREMENT,
                id TEXT NOT NULL UNIQUE CHECK(octet_length(id)=32),
                profile TEXT NOT NULL,
                session_id TEXT NOT NULL CHECK(octet_length(session_id)=32),
                area TEXT NOT NULL CHECK(area IN ('memory','skills')),
                origin TEXT NOT NULL CHECK(origin IN ('chat','learn','review')),
                status INTEGER NOT NULL CHECK(status BETWEEN 0 AND 6),
                created INTEGER NOT NULL,
                updated INTEGER NOT NULL CHECK(updated>=created),
                payload BLOB CHECK(octet_length(payload) BETWEEN 1 AND 1572864),
                checksum BLOB CHECK(octet_length(checksum)=32),
                ticket TEXT CHECK(octet_length(ticket)=32),
                retained INTEGER NOT NULL DEFAULT 0 CHECK(retained IN (0,1) AND (retained=0 OR status<>0)),
                CHECK((status<3)=(payload IS NOT NULL)),
                CHECK((status<3)=(checksum IS NOT NULL)),
                CHECK((status=1)=(ticket IS NOT NULL))
            ) STRICT;
            CREATE INDEX IF NOT EXISTS library_state ON library_inbox(profile,status,updated);
            CREATE INDEX IF NOT EXISTS library_parent ON library_inbox(session_id);
            CREATE TRIGGER IF NOT EXISTS detach_library_items AFTER DELETE ON sessions BEGIN
                DELETE FROM library_inbox WHERE session_id=old.id AND profile=old.profile AND status NOT IN (1,2);
                UPDATE library_inbox SET retained=1 WHERE session_id=old.id AND profile=old.profile;
            END;
            CREATE TRIGGER IF NOT EXISTS drop_shared_library_items AFTER INSERT ON api_managed BEGIN
                DELETE FROM library_inbox WHERE session_id=new.session_id;
            END;
            """);
        schema.ExecuteNonQuery();
    }

    internal LibraryMode GetLibraryMode(string area) => Read(tx => LibraryModeFor(tx, area));

    private LibraryMode LibraryModeFor(SqliteTransaction tx, string area)
    {
        if (area is not ("memory" or "skills")) throw new ArgumentOutOfRangeException(nameof(area));
        using var select = Command(tx, "SELECT enabled,revision FROM library_modes WHERE profile=$profile AND area=$area",
            ("profile", Profile), ("area", area));
        using var row = select.ExecuteReader();
        if (!row.Read()) return new(this, area, false, 0);
        if (row.GetInt64(0) is not (0 or 1) || row.GetInt64(1) <= 0)
            throw new InvalidDataException("This library mode is damaged.");
        return new(this, area, row.GetBoolean(0), row.GetInt64(1));
    }

    internal LibraryMode SetLibraryMode(LibraryMode expected, bool enabled) => Write(tx =>
    {
        CheckMode(tx, expected);
        if (expected.Enabled == enabled) return expected;
        using var save = Command(tx, """
            INSERT INTO library_modes(profile,area,enabled,revision) VALUES($profile,$area,$enabled,1)
            ON CONFLICT(profile,area) DO UPDATE SET enabled=excluded.enabled,revision=revision+1
            """, ("profile", Profile), ("area", expected.Area), ("enabled", enabled));
        save.ExecuteNonQuery();
        return LibraryModeFor(tx, expected.Area);
    });

    private void CheckMode(SqliteTransaction tx, LibraryMode expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected != LibraryModeFor(tx, expected.Area))
            throw new InvalidOperationException("The library review setting changed. Check the current setting and try again.");
    }

    private void CheckLibraryParent(SqliteTransaction tx, string id)
    {
        using var parent = Command(tx, $"""
            SELECT s.archived FROM sessions s WHERE {PrivateScope} AND s.id=$id
            """, ("profile", Profile), ("id", id));
        if (parent.ExecuteScalar() is not long archived) throw Missing();
        if (archived != 0) throw new InvalidOperationException("Restore this chat before approving library changes.");
    }
}
