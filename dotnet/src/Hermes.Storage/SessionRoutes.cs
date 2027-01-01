using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed record SessionRoute(string Id, string Origin);

public sealed partial class SessionStore
{
    private static void CreateRouteTable(SqliteTransaction tx)
    {
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS session_routes (
                session_id TEXT PRIMARY KEY REFERENCES sessions(id) ON DELETE CASCADE,
                destination TEXT NOT NULL,
                origin TEXT NOT NULL
            ) STRICT, WITHOUT ROWID;
            """);
        schema.ExecuteNonQuery();
    }

    private static SessionRoute? Route(SqliteTransaction tx, string id)
    {
        using var read = Command(tx, "SELECT destination, origin FROM session_routes WHERE session_id=$id", ("id", id));
        using var row = read.ExecuteReader();
        return row.Read() ? new(row.GetString(0), row.GetString(1)) : null;
    }

    internal (SessionInfo Session, SessionRoute? Route) Destination(string id) =>
        Read(tx => (Require(tx, id), Route(tx, id)));

    // The existing revision counter includes route, queue and transcript reversals.
    internal (LiveBoundary Boundary, long Revision) ReviewModel(string id) =>
        Read(tx => (ReadLiveBoundary(tx, id) ?? throw Missing(), MixtureRevision(tx, id)));

    private static void Bind(SqliteTransaction tx, string id, SessionRoute route)
    {
        using var bind = Command(tx, """
            INSERT INTO session_routes(session_id,destination,origin) VALUES($id,$destination,$origin)
            ON CONFLICT(session_id) DO UPDATE SET destination=excluded.destination, origin=excluded.origin
            """, ("id", id), ("destination", route.Id), ("origin", route.Origin));
        bind.ExecuteNonQuery();
    }

    internal SessionInfo CreateBound(string? title, string? workspace, string? model, SessionRoute route,
        bool localModel = false, bool interactive = false) => Write(tx =>
    {
        var row = InsertSession(tx, CleanTitle(title ?? (localModel ? "Local model" : "New chat")), workspace, model);
        if (title != null) MarkTitle(tx, row.Id);
        Bind(tx, row.Id, route);
        if (interactive) RecordInteractive(tx, row);
        return row;
    });

    internal SessionInfo ChangeDestination(string id, SessionRoute? expected, string? priorModel,
        int messageCount, SessionRoute destination, string model, long? revision = null) => Write(tx =>
    {
        var row = Require(tx, id);
        if (row.ApiManaged || row.Archived || row.Model != priorModel || row.MessageCount != messageCount || Route(tx, id) != expected)
            throw new InvalidOperationException("The chat changed. Reopen it before choosing the provider and model.");
        if (revision.HasValue && (MixtureRevision(tx, id) != revision ||
            ReadLiveBoundary(tx, id) is not { Queued: false, Automatic: false }))
            throw new InvalidOperationException("The conversation or queue changed. Review the model again.");
        using var update = Command(tx, "UPDATE sessions SET model=$model WHERE id=$id", ("model", model), ("id", id));
        update.ExecuteNonQuery();
        Bind(tx, id, destination);
        return row with { Model = model };
    });
}
