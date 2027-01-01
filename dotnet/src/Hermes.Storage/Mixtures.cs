using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public enum MixtureStatus { Incomplete, Completed, Cancelled, Failed, Declined }
public enum MixtureRequestStatus { Unconfirmed, Succeeded, Failed }

public sealed record MixtureRequestReceipt(int Index, bool Aggregator, string RouteId, string Origin,
    string Model, DateTimeOffset StartedAt, MixtureRequestStatus Status, TokenUsage? Usage);
public sealed record MixtureReceipt(string Id, string SessionId, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
    MixtureStatus Status, IReadOnlyList<MixtureRequestReceipt> Requests);
public sealed record MixtureRouteUsage(string RouteId, string Origin, string Model,
    long Requests, long UnknownUsageRequests, TokenUsage Totals);

internal sealed record MixtureDestination(SessionRoute Route, string Model);

internal sealed class MixtureSnapshot(string id, SessionInfo? session, SessionRoute? route, string prompt)
{
    internal string SessionId { get; } = id;
    internal SessionInfo? Session { get; } = session;
    internal SessionRoute? Route { get; } = route;
    internal string Prompt { get; } = prompt;
}

internal sealed class MixtureLease(string sessionId)
{
    internal string SessionId { get; } = sessionId;
    internal string Id { get; } = Guid.NewGuid().ToString("N");
}

internal sealed class MixtureRequest { }

public sealed partial class SessionStore
{
    // Only receipts are durable. No advisor payload, original prompt, credentials,
    // draft, approval token or resumable provider operation is stored here.
    private static void MixtureSchema(SqliteTransaction tx)
    {
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS mixture_runs (
                id TEXT PRIMARY KEY NOT NULL CHECK(length(id)=32 AND id NOT GLOB '*[^0-9a-f]*'),
                session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                advisors INTEGER NOT NULL CHECK(advisors BETWEEN 2 AND 3),
                started INTEGER NOT NULL CHECK(started BETWEEN 1 AND 3155378975999999999),
                status INTEGER NOT NULL DEFAULT 0 CHECK(status BETWEEN 0 AND 4),
                finished INTEGER CHECK(finished BETWEEN started AND 3155378975999999999),
                CHECK((status=0)=(finished IS NULL))
            ) STRICT;
            CREATE INDEX IF NOT EXISTS mixture_history ON mixture_runs(session_id,started DESC);
            CREATE TABLE IF NOT EXISTS mixture_requests (
                run_id TEXT NOT NULL REFERENCES mixture_runs(id) ON DELETE CASCADE,
                position INTEGER NOT NULL CHECK(position BETWEEN 0 AND 3),
                route_id TEXT NOT NULL CHECK(length(route_id) IN (0,64)),
                origin TEXT NOT NULL CHECK(octet_length(origin)<=2048),
                model TEXT NOT NULL CHECK(octet_length(model) BETWEEN 1 AND 1024),
                started INTEGER NOT NULL CHECK(started BETWEEN 1 AND 3155378975999999999),
                status INTEGER NOT NULL DEFAULT 0 CHECK(status BETWEEN 0 AND 2),
                input INTEGER CHECK(input>=0),
                output INTEGER CHECK(output>=0),
                cached INTEGER CHECK(cached>=0),
                CHECK((input IS NULL)=(output IS NULL) AND (input IS NULL)=(cached IS NULL)),
                CHECK(status<>0 OR input IS NULL),
                PRIMARY KEY(run_id,position)
            ) STRICT, WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS mixture_revisions (
                session_id TEXT PRIMARY KEY NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                revision INTEGER NOT NULL CHECK(revision>0)
            ) STRICT, WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS mixture_prompts (
                message_id INTEGER PRIMARY KEY REFERENCES messages(id) ON DELETE CASCADE
            ) STRICT;
            """);
        schema.ExecuteNonQuery();

        // Observe reversals as well as end state. Accounting changes alone do not
        // invalidate a run while its advisors are reporting usage concurrently.
        const string session = """
            old.profile IS NOT new.profile OR old.title IS NOT new.title OR old.workspace IS NOT new.workspace
                OR old.model IS NOT new.model OR old.parent IS NOT new.parent OR old.draft IS NOT new.draft
                OR old.pinned<>new.pinned OR old.archived<>new.archived OR old.created<>new.created
                OR old.updated<>new.updated
            """;
        Bump("sessions", "UPDATE", "=new.id", session);
        Bump("mixture_runs", "INSERT", "=new.session_id");
        foreach (string table in new[] { "messages", "session_routes", "queued_inputs", "api_managed" })
        {
            Bump(table, "INSERT", "=new.session_id");
            Bump(table, "UPDATE", " IN (old.session_id,new.session_id)");
            Bump(table, "DELETE", "=old.session_id");
        }

        void Bump(string table, string operation, string affected, string condition = "1")
        {
            using var trigger = Command(tx, $"""
                CREATE TRIGGER IF NOT EXISTS mixture_{table}_{operation} AFTER {operation} ON {table}
                WHEN {condition} BEGIN
                    INSERT INTO mixture_revisions(session_id,revision)
                    SELECT id,1 FROM sessions WHERE id{affected}
                    ON CONFLICT(session_id) DO UPDATE SET revision=revision+1;
                END;
                """);
            trigger.ExecuteNonQuery();
        }
    }
}
