using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    private LifetimeFile? _retentionLease;
    private string? _retentionToken;

    // Unlike the on-demand worker registration, this shared lease covers an
    // idle client with unsaved UI state. Only the very first writer may mint it.
    private void OpenRetention(SqliteTransaction tx, bool fresh)
    {
        if (_databasePath == null) return;
        try
        {
            if (fresh)
            {
                string token = Guid.NewGuid().ToString("N");
                using var owner = new LifetimeFile(_databasePath, _identity, token, true, true, retention: true);
                using var record = Command(tx, """
                    INSERT INTO retention_database(id,database_key,token,stamp) VALUES(1,$database,$token,$stamp)
                    """, ("database", RetentionDatabase), ("token", token), ("stamp", owner.Stamp));
                record.ExecuteNonQuery();
            }
            using var query = Command(tx, """
                SELECT token,stamp FROM retention_database WHERE id=1 AND database_key=$database
                    AND octet_length(token)=32 AND octet_length(stamp) BETWEEN 1 AND 256
                """, ("database", RetentionDatabase));
            using var row = query.ExecuteReader();
            if (!row.Read()) return;
            _retentionToken = row.GetString(0);
            _retentionLease = new LifetimeFile(_databasePath, _identity, _retentionToken, false, false, row.GetString(1), true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A client unable to register must not remain invisible to a sweeper.
            // No later opener is allowed to recreate a missing or damaged proof.
            DisableRetention(tx);
        }
    }

    private static void DisableRetention(SqliteTransaction tx)
    {
        using var disable = Command(tx, "DELETE FROM retention_database");
        disable.ExecuteNonQuery();
    }

    private bool RetentionReady(SqliteTransaction tx)
    {
        if (_retentionLease == null || _retentionToken == null) return false;
        try { _retentionLease.Recheck(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        using var query = Command(tx, """
            SELECT 1 FROM retention_database,pragma_user_version,pragma_application_id
            WHERE id=1 AND database_key=$database AND token=$token AND stamp=$stamp
                AND user_version=$version AND application_id=$app
            """, ("database", RetentionDatabase), ("token", _retentionToken), ("stamp", _retentionLease.Stamp),
            ("version", SchemaVersion), ("app", ApplicationId));
        return query.ExecuteScalar() != null;
    }

    internal bool RetentionCapable => Read(RetentionReady);

    internal bool RetentionAlone() => Write(RetentionAlone);

    private bool RetentionAlone(SqliteTransaction tx)
    {
        if (!RetentionReady(tx)) return false;
        // Every opener must acquire this same SQLite writer before it can join.
        // No other live handle may still hold the shared file lock at the probe.
        string stamp = _retentionLease!.Stamp;
        _retentionLease.Dispose();
        _retentionLease = null;
        bool alone;
        try
        {
            using var probe = new LifetimeFile(_databasePath!, _identity, _retentionToken!, false, true, stamp, true);
            alone = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { alone = false; }
        try
        {
            _retentionLease = new LifetimeFile(_databasePath!, _identity, _retentionToken!, false, false, stamp, true);
            return alone;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DisableRetention(tx);
            return false;
        }
    }

    internal string? ReadRetentionPolicy() => Read(tx => RetentionReady(tx) ? Policy(tx).Value : null);

    private (string? Value, long Revision) Policy(SqliteTransaction tx)
    {
        using var read = Command(tx, "SELECT policy,revision FROM retention_policies WHERE profile=$profile", ("profile", Profile));
        using var row = read.ExecuteReader();
        return row.Read() ? (row.GetString(0), row.GetInt64(1)) : (null, 0);
    }

    internal bool SetRetentionPolicy(string? expected, string replacement, Func<bool> stillApproved, bool requireAlone = true)
    {
        ArgumentNullException.ThrowIfNull(stillApproved);
        ArgumentException.ThrowIfNullOrWhiteSpace(replacement);
        if (replacement.Length > 4096 || Encoding.UTF8.GetByteCount(replacement) > 4096 ||
            JsonElement.Parse(replacement, new() { AllowDuplicateProperties = false, MaxDepth = 16 }).ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Expected a bounded retention policy object.", nameof(replacement));
        return Write(tx =>
        {
            if (!(requireAlone ? RetentionAlone(tx) : RetentionReady(tx)) || Policy(tx).Value != expected ||
                !stillApproved() || !RetentionReady(tx))
                return false;
            using var change = Command(tx, """
                INSERT INTO retention_policies(profile,policy,revision) VALUES($profile,$policy,1)
                ON CONFLICT(profile) DO UPDATE SET policy=excluded.policy, revision=revision+1
                """, ("profile", Profile), ("policy", replacement));
            return change.ExecuteNonQuery() == 1;
        });
    }
}
