using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed record RecoveryScope(ChatSelection Selected, string HomeIdentity);

internal sealed record RecoveryMetadata(string Id, string CheckpointId, string Path, DateTimeOffset CreatedAt,
    DateTimeOffset RetainedAt, string WorkspaceIdentity, int Bytes, string Digest);

public sealed partial class SessionStore
{
    internal const int RecoveryBytes = 64 * 1024;
    internal const int RecoveryCount = 20;
    private string? _recoveryStamp;

    private static void RecoverySchema(SqliteTransaction tx)
    {
        using var create = Command(tx, $"""
            CREATE TABLE IF NOT EXISTS file_recovery (
                id TEXT PRIMARY KEY NOT NULL CHECK(length(id)=32),
                session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE RESTRICT,
                checkpoint TEXT NOT NULL CHECK(length(checkpoint)=32),
                path TEXT NOT NULL CHECK(octet_length(path) BETWEEN 1 AND 1024),
                created INTEGER NOT NULL,
                retained INTEGER NOT NULL,
                workspace_identity TEXT NOT NULL CHECK(length(workspace_identity)=64),
                digest TEXT NOT NULL CHECK(length(digest)=64),
                body BLOB NOT NULL CHECK(length(body)<={RecoveryBytes}),
                UNIQUE(session_id,checkpoint,path)
            ) STRICT;
            CREATE TRIGGER IF NOT EXISTS require_private_recovery BEFORE INSERT ON file_recovery
                WHEN EXISTS(SELECT 1 FROM api_managed WHERE session_id=new.session_id) BEGIN
                SELECT RAISE(ABORT,'Retained file versions require a private chat.');
            END;
            CREATE TRIGGER IF NOT EXISTS keep_recovery_private BEFORE INSERT ON api_managed
                WHEN EXISTS(SELECT 1 FROM file_recovery WHERE session_id=new.session_id) BEGIN
                SELECT RAISE(ABORT,'Forget retained file versions before sharing this chat.');
            END;
            CREATE TRIGGER IF NOT EXISTS keep_recovery_unshared BEFORE UPDATE OF session_id ON api_managed
                WHEN EXISTS(SELECT 1 FROM file_recovery WHERE session_id=new.session_id) BEGIN
                SELECT RAISE(ABORT,'Forget retained file versions before sharing this chat.');
            END;
            CREATE TRIGGER IF NOT EXISTS keep_recovery_owner BEFORE UPDATE OF id,profile,created ON sessions
                WHEN (old.id<>new.id OR old.profile<>new.profile OR old.created<>new.created)
                    AND EXISTS(SELECT 1 FROM file_recovery WHERE session_id=old.id) BEGIN
                SELECT RAISE(ABORT,'Forget retained file versions before changing the chat owner.');
            END;
            """);
        create.ExecuteNonQuery();
    }

    private static void RequireNoRecovery(SqliteTransaction tx, string id, string profile)
    {
        using var exists = Command(tx, """
            SELECT 1 FROM file_recovery f JOIN sessions s ON s.id=f.session_id
            WHERE s.id=$id AND s.profile=$profile LIMIT 1
            """, ("id", id), ("profile", profile));
        if (exists.ExecuteScalar() != null)
            throw new InvalidOperationException("Forget retained file versions before permanently deleting this chat.");
    }

    private void CheckRecovery(SqliteTransaction tx, RecoveryScope scope)
    {
        CheckRecoveryDatabase();
        VerifySelection(tx, scope.Selected);
        if (scope.HomeIdentity.Length != 64 ||
            ReadLiveBoundary(tx, scope.Selected.Id) is not { Queued: false, Automatic: false })
            throw new InvalidOperationException("Choose an idle private chat with no queued turns.");
    }

    private void CheckRecoveryDatabase()
    {
        if (_databasePath == null || DatabaseIdentity.RecoveryIdentity(_databasePath) is not { } current ||
            current.Id != _identity)
            throw new InvalidOperationException("File recovery requires the original private database with owner-only access.");
        string stamp = $"{RetentionDatabase}:{current.Birth:x16}:{current.Fraction:x16}";
        _recoveryStamp ??= stamp;
        if (_recoveryStamp != stamp) throw RecoveryChanged();
    }

    private static string RecoveryDigest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // Bind both the metadata and the selected bytes to the physical home, database and chat lifetime.
    // The projected metadata alone suffices to check a listing. Only a selected item can load its body.
    private string RecoveryId(RecoveryScope scope, RecoveryMetadata row) =>
        RecoveryDigest(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1, Profile, scope.HomeIdentity, Database = _recoveryStamp, scope.Selected.Id,
            ChatCreated = scope.Selected.CreatedAt.UtcTicks, row.CheckpointId, row.Path,
            Created = row.CreatedAt.UtcTicks, Retained = row.RetainedAt.UtcTicks,
            row.WorkspaceIdentity, row.Bytes, row.Digest
        }))[..32];

    private static InvalidOperationException RecoveryChanged() =>
        new("The retained version or its owner changed. Reopen the original profile and chat.");

    private void CheckRecoveryCapacity(SqliteTransaction tx)
    {
        using var quota = Command(tx, """
            SELECT count(*) FROM file_recovery f JOIN sessions s ON s.id=f.session_id WHERE s.profile=$profile
            """, ("profile", Profile));
        if ((long)quota.ExecuteScalar()! >= RecoveryCount)
            throw new InvalidOperationException("This profile already has 20 retained versions. Forget one before retaining another.");
    }

    internal RecoveryMetadata RetainFile(RecoveryScope scope, string workspaceIdentity, string checkpoint,
        string path, DateTimeOffset created, byte[] bytes, Action verify) => Write(tx =>
    {
        CheckRecovery(tx, scope);
        if (bytes.Length > RecoveryBytes || Encoding.UTF8.GetByteCount(path) is < 1 or > 1024 ||
            !Guid.TryParseExact(checkpoint, "N", out _) || workspaceIdentity.Length != 64)
            throw new ArgumentException("Choose a live file version of at most 64 KiB with a short workspace path.");
        CheckRecoveryCapacity(tx);
        var row = new RecoveryMetadata("", checkpoint, path, created, DateTimeOffset.UtcNow, workspaceIdentity,
            bytes.Length, RecoveryDigest(bytes));
        row = row with { Id = RecoveryId(scope, row) };
        using var insert = Command(tx, """
            INSERT INTO file_recovery(id,session_id,checkpoint,path,created,retained,workspace_identity,digest,body)
            VALUES($id,$session,$checkpoint,$path,$created,$retained,$workspace,$digest,$body)
            ON CONFLICT(session_id,checkpoint,path) DO NOTHING
            """, ("id", row.Id), ("session", scope.Selected.Id), ("checkpoint", checkpoint), ("path", path),
            ("created", created.UtcTicks), ("retained", row.RetainedAt.UtcTicks), ("workspace", workspaceIdentity),
            ("digest", row.Digest), ("body", bytes));
        if (insert.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("This file version is already retained.");
        verify();
        CheckRecoveryDatabase();
        return row;
    });

    internal IReadOnlyList<RecoveryMetadata> RecoveryList(RecoveryScope scope, bool requireCapacity = false) => Read(tx =>
    {
        var rows = RecoveryRows(tx, scope, null);
        if (requireCapacity) CheckRecoveryCapacity(tx);
        return rows;
    });

    private List<RecoveryMetadata> RecoveryRows(SqliteTransaction tx, RecoveryScope scope, string? id)
    {
        CheckRecovery(tx, scope);
        using var query = Command(tx, """
            SELECT id,checkpoint,path,created,retained,workspace_identity,length(body),digest
            FROM file_recovery WHERE session_id=$session AND ($id IS NULL OR id=$id)
            ORDER BY retained DESC,id LIMIT $limit
            """, ("session", scope.Selected.Id), ("id", id), ("limit", RecoveryCount + 1));
        using var reader = query.ExecuteReader();
        var rows = new List<RecoveryMetadata>();
        while (reader.Read())
        {
            var row = new RecoveryMetadata(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                Utc(reader.GetInt64(3)), Utc(reader.GetInt64(4)), reader.GetString(5), reader.GetInt32(6), reader.GetString(7));
            if (rows.Count >= RecoveryCount || row.Bytes is < 0 or > RecoveryBytes || RecoveryId(scope, row) != row.Id)
                throw RecoveryChanged();
            rows.Add(row);
        }
        return rows;
    }

    internal RecoveryMetadata FindRecovery(RecoveryScope scope, string id) =>
        Read(tx => RecoveryRow(tx, scope, id));

    private RecoveryMetadata RecoveryRow(SqliteTransaction tx, RecoveryScope scope, string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("Choose an exact retained version ID.");
        return RecoveryRows(tx, scope, id).SingleOrDefault() ?? throw RecoveryChanged();
    }

    internal byte[] RecoveryBody(RecoveryScope scope, RecoveryMetadata selected) =>
        Read(tx => ReadRecoveryBody(tx, scope, selected));

    private byte[] ReadRecoveryBody(SqliteTransaction tx, RecoveryScope scope, RecoveryMetadata selected)
    {
        if (RecoveryRow(tx, scope, selected.Id) != selected) throw RecoveryChanged();
        using var content = Command(tx, """
            SELECT body FROM file_recovery WHERE session_id=$session AND id=$id AND length(body)=$size
            """, ("session", scope.Selected.Id), ("id", selected.Id), ("size", selected.Bytes));
        if (content.ExecuteScalar() is not byte[] body || RecoveryDigest(body) != selected.Digest)
            throw RecoveryChanged();
        return body;
    }

    // Serialize the final create-new rename with deletion and with removal of this exact version.
    // A crash cannot replay this operation. It changes no database state.
    internal void PublishRecovery(RecoveryScope scope, RecoveryMetadata selected, Action publish) => Write(tx =>
    {
        _ = ReadRecoveryBody(tx, scope, selected);
        CheckRecoveryDatabase();
        publish();
    });

    internal void ForgetRecovery(RecoveryScope scope, RecoveryMetadata selected, Action verify) => Write(tx =>
    {
        if (RecoveryRow(tx, scope, selected.Id) != selected) throw RecoveryChanged();
        using var delete = Command(tx, "DELETE FROM file_recovery WHERE session_id=$session AND id=$id",
            ("session", scope.Selected.Id), ("id", selected.Id));
        if (delete.ExecuteNonQuery() != 1) throw RecoveryChanged();
        verify();
        CheckRecoveryDatabase();
    });
}
