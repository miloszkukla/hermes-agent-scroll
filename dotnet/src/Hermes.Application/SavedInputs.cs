using System.Text;
using System.Text.Json;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Application;

public sealed record SavedInput(string Kind, string Id, string Text, ChatAttachment[] Files, bool Unconfirmed, string? Workspace = null);

/// <summary>One-time local handoff for attachments and remote drafts explicitly saved at close.</summary>
public static class SavedInputs
{
    private const int MaxBytes = 64 * 1024 * 1024;
    private static string PathFor(string home) => Path.Combine(home, "desktop-drafts.db");

    private static SqliteConnection Open(string home)
    {
        var path = PathFor(home);
        using var admission = ProfileLedgerGuard.Enter(path);
        if (new FileInfo(path).LinkTarget != null)
            throw new IOException("The draft store cannot be a symbolic link.");
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, DefaultTimeout = 2
        }.ToString());
        try
        {
            db.Open();
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using var schema = db.CreateCommand();
            schema.CommandText = """
                PRAGMA secure_delete=ON;
                CREATE TABLE IF NOT EXISTS drafts(
                    scope TEXT NOT NULL, kind TEXT NOT NULL, chat TEXT NOT NULL, payload BLOB NOT NULL,
                    PRIMARY KEY(scope,kind,chat)
                );
                CREATE TABLE IF NOT EXISTS draft_activity(
                    chat TEXT PRIMARY KEY NOT NULL, changed INTEGER NOT NULL CHECK(changed>0)
                ) STRICT, WITHOUT ROWID;
                """;
            schema.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? transaction,
        string sql, string scope, string kind, string id)
    {
        var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$chat", id);
        return command;
    }

    /// <summary>Read pending local attachments without consuming them or looking up any gateway payload.</summary>
    public static IReadOnlyList<SavedInput> Local(Profile profile) => Local(profile.Home);

    public static IReadOnlyList<SavedInput> Local(string profileHome)
    {
        var path = PathFor(profileHome);
        if (new FileInfo(path).LinkTarget != null) throw new IOException("The draft store cannot be a symbolic link.");
        if (!File.Exists(path)) return [];
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        db.Open();
        using var policy = db.CreateCommand();
        policy.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;";
        policy.ExecuteNonQuery();
        using var snapshot = db.BeginTransaction(deferred: true);
        using var schema = db.CreateCommand();
        schema.Transaction = snapshot;
        schema.CommandText = """
            SELECT COUNT(*) FROM pragma_table_list WHERE schema='main' AND name='drafts' AND type='table' AND ncol=4
            AND (SELECT COUNT(*) FROM pragma_table_xinfo('drafts') WHERE hidden=0 AND
                 ((name IN ('scope','kind','chat') AND type='TEXT') OR (name='payload' AND type='BLOB')))=4
            """;
        if (Convert.ToInt64(schema.ExecuteScalar()) != 1)
            throw new InvalidDataException("This is not a native desktop draft store.");
        using var read = db.CreateCommand();
        read.Transaction = snapshot;
        read.CommandText = """
            SELECT length(CAST(payload AS BLOB)),length(CAST(kind AS BLOB)),length(CAST(chat AS BLOB)),kind,chat,payload
            FROM main.drafts NOT INDEXED WHERE scope='local' COLLATE BINARY LIMIT 513
            """;
        using var reader = read.ExecuteReader();
        var result = new List<SavedInput>();
        long remaining = MaxBytes;
        while (reader.Read())
        {
            long length = reader.GetInt64(0);
            if (result.Count >= 512 || length < 1 || length > remaining || reader.GetInt64(1) > 4 || reader.GetInt64(2) > 256)
                throw new InvalidDataException("Local draft attachments exceed the backup limits.");
            remaining -= length;
            var input = JsonSerializer.Deserialize<SavedInput>((byte[])reader.GetValue(5)) ?? throw new InvalidDataException();
            if (input.Kind != reader.GetString(3) || input.Id != reader.GetString(4) ||
                input.Kind is not ("new" or "chat") || (input.Kind == "new") != (input.Id.Length == 0) || input.Text != "")
                throw new InvalidDataException("Invalid local draft binding.");
            Validate(input);
            result.Add(input);
        }
        return result.OrderBy(item => item.Kind, StringComparer.Ordinal).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
    }

    public static void Save(Profile profile, string scope, IEnumerable<SavedInput> inputs) => Save(profile.Home, scope, inputs);

    private static void Changed(SqliteConnection db, SqliteTransaction transaction, string scope, string kind, string id)
    {
        if (scope != "local" || kind != "chat") return;
        using var update = db.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            INSERT INTO draft_activity(chat,changed) VALUES($id,$now)
            ON CONFLICT(chat) DO UPDATE SET changed=MAX(changed,excluded.changed)
            """;
        update.Parameters.AddWithValue("$id", id);
        update.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.UtcTicks);
        update.ExecuteNonQuery();
    }

    public static void Save(string profileHome, string scope, IEnumerable<SavedInput> inputs)
    {
        using var lease = RetentionLease.SavedDraft(profileHome);
        using var db = Open(profileHome);
        using var transaction = db.BeginTransaction();
        foreach (var input in inputs)
        {
            Validate(input);
            var data = JsonSerializer.SerializeToUtf8Bytes(input);
            if (data.Length > MaxBytes) throw new IOException("This draft is too large to save.");
            using var save = Command(db, transaction, """
                INSERT INTO drafts(scope,kind,chat,payload) VALUES ($scope,$kind,$chat,$payload)
                ON CONFLICT(scope,kind,chat) DO NOTHING
                """, scope, input.Kind, input.Id);
            save.Parameters.AddWithValue("$payload", data);
            if (save.ExecuteNonQuery() != 1)
                throw new IOException("A draft for this chat was already saved in another window. Keep this window open or discard its unsaved input.");
            Changed(db, transaction, scope, input.Kind, input.Id);
        }
        transaction.Commit();
    }

    public static SavedInput? Take(Profile profile, string scope, string kind, string id)
    {
        using var lease = RetentionLease.SavedDraft(profile.Home);
        if (!File.Exists(PathFor(profile.Home))) return null;
        using var db = Open(profile.Home);
        using var transaction = db.BeginTransaction();
        using var read = Command(db, transaction, """
            SELECT length(payload),payload FROM drafts WHERE scope=$scope AND kind=$kind AND chat=$chat
            """, scope, kind, id);
        SavedInput input;
        using (var row = read.ExecuteReader())
        {
            if (!row.Read()) return null;
            if (row.GetInt64(0) > MaxBytes) throw new InvalidDataException("This saved draft is too large.");
            input = JsonSerializer.Deserialize<SavedInput>((byte[])row.GetValue(1)) ?? throw new InvalidDataException();
            if (input.Kind != kind || input.Id != id) throw new InvalidDataException("Draft belongs to a different chat.");
            Validate(input);
        }
        using var remove = Command(db, transaction,
            "DELETE FROM drafts WHERE scope=$scope AND kind=$kind AND chat=$chat", scope, kind, id);
        if (remove.ExecuteNonQuery() == 1) Changed(db, transaction, scope, kind, id);
        transaction.Commit();
        return input;
    }

    public static void Remove(Profile profile, string scope, string kind, string id)
    {
        using var lease = RetentionLease.SavedDraft(profile.Home);
        if (!File.Exists(PathFor(profile.Home))) return;
        using var db = Open(profile.Home);
        using var transaction = db.BeginTransaction();
        using var remove = Command(db, transaction,
            "DELETE FROM drafts WHERE scope=$scope AND kind=$kind AND chat=$chat", scope, kind, id);
        if (remove.ExecuteNonQuery() == 1) Changed(db, transaction, scope, kind, id);
        transaction.Commit();
    }

    public static void Validate(SavedInput input)
    {
        if (input.Text == null || Encoding.UTF8.GetByteCount(input.Text) > 4 * 1024 * 1024 ||
            input.Files is not { Length: <= Attachments.Limit })
            throw new InvalidDataException("A draft can include up to five attachments and 4 MiB of text.");
        foreach (var file in input.Files)
        {
            if (file == null || string.IsNullOrEmpty(file.Name) || file.Name.Length > 1024 ||
                file.MediaType is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp" or "text/plain") ||
                file.DataBase64 == null || file.DataBase64.Length > (Attachments.MaxFileBytes + 2) / 3 * 4 ||
                Convert.FromBase64String(file.DataBase64).Length > (file.MediaType == "text/plain" ? Attachments.MaxTextBytes : Attachments.MaxFileBytes))
                throw new InvalidDataException("This draft has an invalid attachment.");
        }
    }
}
