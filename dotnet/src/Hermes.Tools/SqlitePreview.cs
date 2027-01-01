using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Hermes.Context;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Hermes.Tools;

/// <summary>Inspect only a detached copy. A model can supply a path, never SQL or a connection string.</summary>
internal static class SqlitePreview
{
    private const int TableLimit = 64, ColumnLimit = 64, TextLimit = 32_768;
    private const string Invalid = "Cannot preview this SQLite snapshot. Use a valid, closed rollback-journal database with ordinary tables.";

    internal static bool IsDatabase(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".db" or ".sqlite" or ".sqlite3";

    internal static bool IsSidecar(string path) =>
        Path.GetExtension(path).ToLowerInvariant().Split('-') is [".sqlite" or ".sqlite3" or ".db", "wal" or "shm" or "journal"];

    internal static string Read(byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ValidateHeader(data);

        // SQLite recommends at least 20 extra bytes for untrusted images. This private buffer
        // stays pinned until the non-pooled in-memory connection has been disposed.
        var copy = new byte[data.Length + 32];
        data.CopyTo(copy, 0);
        var pin = GCHandle.Alloc(copy, GCHandleType.Pinned);
        try
        {
            using var db = new SqliteConnection("Data Source=:memory:;Pooling=False;Cache=Private");
            db.Open();
            Require(raw.sqlite3_deserialize(db.Handle!, "main", pin.AddrOfPinnedObject(), data.Length, copy.Length,
                raw.SQLITE_DESERIALIZE_READONLY));
            Restrict(db, token);
            return Describe(db, token);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidCastException or OverflowException or EntryPointNotFoundException)
        {
            // SQLite diagnostics can include raw schema text and identifiers.
            token.ThrowIfCancellationRequested();
            throw new InvalidDataException(Invalid);
        }
        finally
        {
            pin.Free();
        }
    }

    private static void ValidateHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 512 or > WorkspaceFiles.MaxFileBytes || !data.StartsWith("SQLite format 3\0"u8))
            throw new InvalidDataException(Invalid);
        int size = BinaryPrimitives.ReadUInt16BigEndian(data[16..]);
        if (size == 1) size = 65_536;
        if (size < 512 || (size & (size - 1)) != 0 || data.Length % size != 0 || data[18] != 1 || data[19] != 1 ||
            !data[24..28].SequenceEqual(data[92..96]) || BinaryPrimitives.ReadUInt32BigEndian(data[28..]) != data.Length / size)
            throw new InvalidDataException(Invalid);
    }

    private static void Require(int status)
    {
        if (status != raw.SQLITE_OK)
            throw new InvalidDataException(Invalid);
    }

    private static void Restrict(SqliteConnection db, CancellationToken token)
    {
        var handle = db.Handle!;
        Require(raw.sqlite3_db_config(handle, raw.SQLITE_DBCONFIG_DEFENSIVE, 1, out _));
        Require(raw.sqlite3_db_config(handle, raw.SQLITE_DBCONFIG_TRUSTED_SCHEMA, 0, out _));
        Require(raw.sqlite3_db_config(handle, raw.SQLITE_DBCONFIG_ENABLE_LOAD_EXTENSION, 0, out _));
        Require(raw.sqlite3_db_config(handle, raw.SQLITE_DBCONFIG_ENABLE_TRIGGER, 0, out _));
        Require(raw.sqlite3_db_config(handle, raw.SQLITE_DBCONFIG_ENABLE_VIEW, 0, out _));
        raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_ATTACHED, 0);
        raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_SQL_LENGTH, 65_536);
        raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_LENGTH, 1_048_576);
        raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_COLUMN, 256);
        raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_EXPR_DEPTH, 32);
        raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_VDBE_OP, 50_000);

        var timer = Stopwatch.StartNew();
        var remaining = 20_000;
        raw.sqlite3_progress_handler(handle, 100, _ =>
            token.IsCancellationRequested || --remaining <= 0 || timer.ElapsedMilliseconds > 2000 ? 1 : 0, null);

        using var settings = db.CreateCommand();
        settings.CommandText = "PRAGMA query_only=ON; PRAGMA temp_store=MEMORY; PRAGMA cell_size_check=ON; PRAGMA ignore_check_constraints=ON;";
        settings.ExecuteNonQuery();

        strdelegate_authorizer authorize = (_, action, first, second, _, _) => action switch
        {
            raw.SQLITE_SELECT => raw.SQLITE_OK,
            raw.SQLITE_READ when first == "sqlite_master" || string.IsNullOrEmpty(second) => raw.SQLITE_OK,
            raw.SQLITE_FUNCTION when second == "count" => raw.SQLITE_OK,
            raw.SQLITE_PRAGMA when first is "quick_check" or "table_list" or "table_xinfo" => raw.SQLITE_OK,
            _ => raw.SQLITE_DENY
        };
        Require(raw.sqlite3_set_authorizer(handle, authorize, null));
    }

    private static string Describe(SqliteConnection db, CancellationToken token)
    {
        using var command = db.CreateCommand();
        // Reject virtual tables before asking for column metadata or running consistency checks.
        command.CommandText = "SELECT 1 FROM main.sqlite_schema WHERE type='table' AND (rootpage IS NULL OR rootpage < 2) LIMIT 1";
        if (command.ExecuteScalar() != null)
            throw new InvalidDataException(Invalid);
        command.CommandText = "PRAGMA main.quick_check(1)";
        if (command.ExecuteScalar() is not "ok")
            throw new InvalidDataException(Invalid);

        var names = new List<string>();
        var omitted = false;
        command.CommandText = "PRAGMA main.table_list";
        using (var tables = command.ExecuteReader())
        {
            while (tables.Read())
            {
                token.ThrowIfCancellationRequested();
                var name = tables.GetString(1);
                if (tables.GetString(2) != "table" || name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (names.Count == TableLimit) { omitted = true; break; }
                if (!SafeName(name)) { omitted = true; continue; }
                names.Add(name);
            }
        }

        var text = new StringBuilder("SQLite schema and row counts\n");
        foreach (var name in names.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var columns = new List<string>();
            // SafeName permits only short ASCII identifiers. Keep quotes even for reserved words.
            command.CommandText = $"PRAGMA main.table_xinfo(\"{name}\")";
            using (var fields = command.ExecuteReader())
            {
                while (fields.Read())
                {
                    if (columns.Count == ColumnLimit) { omitted = true; break; }
                    var field = fields.GetString(1);
                    if (fields.GetInt32(6) != 0 || !SafeName(field)) { omitted = true; continue; }
                    columns.Add($"{field} {Affinity(fields.GetString(2))}");
                }
            }
            command.CommandText = $"SELECT count(*) FROM main.\"{name}\" NOT INDEXED";
            if (command.ExecuteScalar() is not long count || count < 0)
                throw new InvalidDataException(Invalid);
            var line = $"{name} ({count} {(count == 1 ? "row" : "rows")})  {string.Join(", ", columns)}\n";
            if (text.Length + line.Length > TextLimit - 64) { omitted = true; break; }
            text.Append(line);
        }
        if (names.Count == 0) text.Append("No displayable tables.\n");
        if (omitted) text.Append("Some tables or columns were omitted.\n");
        return text.ToString();
    }

    private static bool SafeName(string name) =>
        name.Length is > 0 and <= 64 && !char.IsAsciiDigit(name[0]) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') &&
        SecretRedactor.Redact(name) == name && !SystemPromptBuilder.ContainsSuspiciousInstructions(name.Replace('_', ' '));

    private static string Affinity(string type)
    {
        if (type.Contains("INT", StringComparison.OrdinalIgnoreCase)) return "INTEGER";
        if (type.Contains("CHAR", StringComparison.OrdinalIgnoreCase) || type.Contains("CLOB", StringComparison.OrdinalIgnoreCase) ||
            type.Contains("TEXT", StringComparison.OrdinalIgnoreCase)) return "TEXT";
        if (type.Length == 0 || type.Contains("BLOB", StringComparison.OrdinalIgnoreCase)) return "BLOB";
        if (type.Contains("REAL", StringComparison.OrdinalIgnoreCase) || type.Contains("FLOA", StringComparison.OrdinalIgnoreCase) ||
            type.Contains("DOUB", StringComparison.OrdinalIgnoreCase)) return "REAL";
        return "NUMERIC";
    }
}
