using Microsoft.Data.Sqlite;

namespace Hermes.Messaging;

internal sealed partial class MessageLedger
{
    internal string JournalId { get; private set; } = "";

    // One writer migrates the existing journal. No second owner opens or recovers it for a review.
    private void RestoreTransferSchema()
    {
        using var transaction = _db.BeginTransaction();
        using var column = Command("SELECT count(*) FROM pragma_table_info('inbox') WHERE name='transfer_revision'");
        column.Transaction = transaction;
        if ((long)column.ExecuteScalar()! == 0)
        {
            using var add = Command("""
                ALTER TABLE inbox ADD COLUMN transfer_revision INTEGER;
                ALTER TABLE inbox ADD COLUMN transfer_at INTEGER;
                """);
            add.Transaction = transaction;
            add.ExecuteNonQuery();
        }
        using var schema = Command("""
            CREATE TABLE IF NOT EXISTS route_revisions(
                scope TEXT PRIMARY KEY, revision INTEGER NOT NULL CHECK(typeof(revision)='integer' AND revision>0)
            );
            INSERT OR IGNORE INTO route_revisions SELECT scope, MAX(selected) FROM route_history GROUP BY scope;
            CREATE TABLE IF NOT EXISTS transfer_publications(
                operation TEXT PRIMARY KEY, scope TEXT NOT NULL, session TEXT NOT NULL, receipt TEXT UNIQUE NOT NULL
            );
            CREATE TABLE IF NOT EXISTS transfer_identity(
                singleton INTEGER PRIMARY KEY CHECK(singleton=1), nonce TEXT NOT NULL
            );
            INSERT OR IGNORE INTO transfer_identity VALUES(1,lower(hex(randomblob(16))));
            """);
        schema.Transaction = transaction;
        schema.ExecuteNonQuery();
        using var id = Command("SELECT nonce FROM transfer_identity WHERE singleton=1");
        id.Transaction = transaction;
        if (id.ExecuteScalar() is not string nonce || !MessagingTransfer.ValidId(nonce))
            throw new InvalidDataException("Invalid messaging journal identity.");
        JournalId = nonce;
        transaction.Commit();
    }

    private long Revision(string scope)
    {
        using var query = Command("SELECT revision FROM route_revisions WHERE scope=$scope", ("scope", scope));
        return (long?)query.ExecuteScalar() ?? 0;
    }

    private void Advance(string scope, SqliteTransaction transaction)
    {
        using var advance = Command("""
            INSERT INTO route_revisions(scope,revision) VALUES($scope,1)
            ON CONFLICT(scope) DO UPDATE SET revision=revision+1
            """, ("scope", scope));
        advance.Transaction = transaction;
        advance.ExecuteNonQuery();
    }

    // A transfer never restarts, and a delayed control cannot claim a later offer after a long turn.
    private SqliteCommand ClaimCommand(string statement, Work item, string state, bool published = false)
    {
        var message = item.Message;
        long now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        long revision = item.TransferRevision ?? -1;
        return Command(statement + """
             WHERE id=$id AND state=$state AND receipt=$receipt AND lane=$scope AND platform=$platform AND bot=$bot
               AND transfer_revision=$revision AND transfer_at BETWEEN $start AND $now
               AND COALESCE((SELECT revision FROM route_revisions WHERE scope=$scope),0)=$current
            """, ("id", item.Id), ("state", state), ("receipt", message.Receipt),
            ("scope", message.ScopeId), ("platform", message.Platform), ("bot", message.BotId),
            ("revision", revision), ("current", published ? checked(revision + 1) : revision),
            ("start", now - 120_000L), ("now", now));
    }

    internal bool TransferCurrent(Work item, bool sending = false, bool published = false)
    {
        lock (_gate)
        {
            using var check = ClaimCommand("SELECT 1 FROM inbox", item, sending ? "sending" : "running", published);
            return check.ExecuteScalar() != null;
        }
    }

    internal string? PublishedSession(string scope, string operation)
    {
        lock (_gate)
        {
            using var query = Command("SELECT session FROM transfer_publications WHERE scope=$scope AND operation=$operation",
                ("scope", scope), ("operation", operation));
            return query.ExecuteScalar() as string;
        }
    }

    // Claim the only permitted send directly. A transfer note never enters the ordinary durable reply queue.
    internal bool BeginTransferSend(Work item, string? operation = null, string? session = null, Func<bool>? permitted = null)
    {
        lock (_gate)
        {
            using var transaction = _db.BeginTransaction();
            using var claim = ClaimCommand("UPDATE inbox SET state='sending',payload=NULL,reply=NULL", item, "running");
            claim.Transaction = transaction;
            if (claim.ExecuteNonQuery() != 1) return false;
            if (operation != null)
            {
                if (session == null || !MessagingTransfer.ValidId(operation) || !MessagingTransfer.ValidId(session)) return false;
                string scope = item.Message.ScopeId;
                using var record = Command("""
                    INSERT OR IGNORE INTO transfer_publications(operation,scope,session,receipt)
                    SELECT $operation,$scope,$session,$receipt
                    WHERE NOT EXISTS (SELECT 1 FROM route_history WHERE scope=$scope AND session=$session)
                    """, ("operation", operation), ("scope", scope), ("session", session), ("receipt", item.Message.Receipt));
                record.Transaction = transaction;
                if (record.ExecuteNonQuery() != 1) return false;
                Bind(scope, session, transaction);
                using var clear = Command("""
                    DELETE FROM model_choices WHERE scope=$scope;
                    DELETE FROM personalities WHERE scope=$scope;
                    """, ("scope", scope));
                clear.Transaction = transaction;
                clear.ExecuteNonQuery();
            }
            if (permitted?.Invoke() == false) return false;
            transaction.Commit();
            return true;
        }
    }
}
