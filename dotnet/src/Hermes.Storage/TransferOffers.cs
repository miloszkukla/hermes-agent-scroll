using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed record TransferSource(string Id, string Title, string Proof);
internal sealed record TransferRoute(long Revision, string? Prior, string Destination);
internal sealed record TransferEntry(string Id, TransferHome Home, TransferSource Source, string Note,
    DateTimeOffset Expires, TransferRoute? Route = null, long Approved = 0, long? Pulled = null)
{
    public override string ToString() => "Private continuation";
}

public sealed partial class SessionStore
{
    private TransferSource TransferSourceAt(SqliteTransaction tx, string id)
    {
        var row = CapturePrivate(tx, id) ?? throw TransferChanged();
        using var busy = Command(tx, """
            SELECT EXISTS(SELECT 1 FROM queued_inputs WHERE session_id=$id)
                OR EXISTS(SELECT 1 FROM worker_outcomes WHERE session_id=$id AND status=0)
                OR EXISTS(SELECT 1 FROM side_jobs WHERE session_id=$id AND status<2)
                OR EXISTS(SELECT 1 FROM side_executions WHERE session_id=$id)
                OR EXISTS(SELECT 1 FROM session_goals WHERE session_id=$id AND status=1)
                OR EXISTS(SELECT 1 FROM session_loops WHERE session_id=$id AND status=1)
                OR EXISTS(SELECT 1 FROM mixture_runs r LEFT JOIN mixture_requests m ON m.run_id=r.id
                    WHERE r.session_id=$id AND (r.status=0 OR m.status=0))
            """, ("id", id));
        if ((long)busy.ExecuteScalar()! != 0)
            throw new InvalidOperationException("Finish pending work in this conversation before sharing a note.");

        // Neither the draft nor any message content is part of the transfer.
        return new(id, row.Title, TransferDigest(new
        {
            row.Id, row.Title, row.CreatedAt, row.UpdatedAt, row.Tail, row.MessageCount, row.PromptRevision,
            row.Revision, row.Pinned, row.Model, row.Workspace, row.Route, row.Parent, row.ExplicitTitle
        }));
    }

    private static TransferEntry? ReadOffer(SqliteTransaction tx, TransferHome home, DateTimeOffset now)
    {
        using var select = Command(tx, """
            SELECT id,session_id,title,source_proof,note,expires,proof,route_revision,prior_session,destination,approved,pulled
            FROM transfer_offers WHERE profile=$profile AND home_id=$home AND revision=$revision
            """, ("profile", home.Profile), ("home", home.Id), ("revision", home.Revision));
        using var row = select.ExecuteReader();
        if (!row.Read() || !TransferLive(Utc(row.GetInt64(5)), now)) return null;
        var item = new TransferEntry(row.GetString(0), home,
            new(row.GetString(1), row.GetString(2), row.GetString(3)), row.GetString(4), Utc(row.GetInt64(5)),
            row.IsDBNull(7) ? null : new(row.GetInt64(7), Text(row, 8), row.GetString(9)),
            row.GetInt64(10), row.IsDBNull(11) ? null : row.GetInt64(11));
        if (TransferDigest(item) != row.GetString(6)) throw TransferChanged();
        return item;
    }

    internal TransferEntry PreviewTransfer(string id, string note, DateTimeOffset now) => Read<TransferEntry>(tx =>
    {
        var home = ReadTransferOwner(tx)?.Home ?? throw new InvalidOperationException("Approve a Telegram destination first.");
        if (ReadOffer(tx, home, now) != null)
            throw new InvalidOperationException("Cancel the current handoff or let it expire before offering another.");
        return new(Guid.NewGuid().ToString("N"), home, TransferSourceAt(tx, id), note, now.AddMinutes(15));
    });

    internal TransferEntry OfferTransfer(TransferEntry item, Func<DateTimeOffset> authorize) => Write(tx =>
    {
        var now = authorize();
        if (item.Route != null || item.Pulled != null || item.Approved != 0 || ReadTransferOwner(tx)?.Home != item.Home ||
            !TransferLive(item.Expires, now) || item.Source != TransferSourceAt(tx, item.Source.Id))
            throw TransferChanged();
        item = item with { Approved = now.ToUnixTimeSeconds() };
        using var insert = Command(tx, """
            DELETE FROM transfer_offers WHERE profile=$profile AND expires<=$now;
            INSERT INTO transfer_offers(profile,id,home_id,revision,session_id,title,source_proof,note,expires,proof,approved)
            VALUES($profile,$id,$home,$revision,$source,$title,$sourceProof,$note,$expires,$proof,$approved)
            ON CONFLICT(profile) DO NOTHING;
            SELECT changes();
            """, ("profile", Profile), ("now", now.UtcTicks), ("id", item.Id), ("home", item.Home.Id),
            ("revision", item.Home.Revision), ("source", item.Source.Id), ("title", item.Source.Title),
            ("sourceProof", item.Source.Proof), ("note", item.Note), ("expires", item.Expires.UtcTicks),
            ("proof", TransferDigest(item)), ("approved", item.Approved));
        if ((long)insert.ExecuteScalar()! != 1 || !TransferLive(item.Expires, authorize())) throw TransferChanged();
        return item;
    });

    private void RemoveOffer(SqliteTransaction tx, TransferEntry item)
    {
        using var remove = Command(tx, """
            DELETE FROM transfer_offers WHERE profile=$profile AND id=$id AND proof=$proof
            """, ("profile", Profile), ("id", item.Id), ("proof", TransferDigest(item)));
        if (remove.ExecuteNonQuery() != 1) throw TransferChanged();
    }

    internal void CancelTransfer(TransferEntry item) => Write(tx =>
    {
        if (ReadTransferOwner(tx)?.Home != item.Home) throw TransferChanged();
        RemoveOffer(tx, item);
    });

    private void CheckOffer(SqliteTransaction tx, TransferEntry item, Func<DateTimeOffset> authorize)
    {
        CheckIdentity();
        if (ReadTransferOwner(tx)?.Home != item.Home || ReadOffer(tx, item.Home, authorize()) != item ||
            TransferSourceAt(tx, item.Source.Id) != item.Source) throw TransferChanged();
    }

    internal void PullTransfer(TransferEntry item, TransferRoute route, Func<DateTimeOffset> authorize,
        Func<bool> disclose) => Write(tx =>
    {
        CheckOffer(tx, item, authorize);
        if (item.Route != null && item.Route != route) throw TransferChanged();
        var now = authorize();
        if (!TransferLive(item.Expires, now) || item.Approved > now.ToUnixTimeSeconds()) throw TransferChanged();
        item = item with { Route = route, Pulled = item.Pulled ?? now.ToUnixTimeSeconds() };
        using var pull = Command(tx, """
            UPDATE transfer_offers SET route_revision=$revision,prior_session=$prior,destination=$destination,proof=$proof,pulled=$pulled
            WHERE profile=$profile AND id=$id
            """, ("revision", route.Revision), ("prior", route.Prior), ("destination", route.Destination),
            ("proof", TransferDigest(item)), ("pulled", item.Pulled), ("profile", Profile), ("id", item.Id));
        if (pull.ExecuteNonQuery() != 1) throw TransferChanged();
        CheckIdentity();
        if (!TransferLive(item.Expires, authorize()) || !disclose()) throw TransferChanged();
    });

    // Keep the source writer and the foreground lease across the isolated
    // creation and the journal CAS. A crash can leave a creation receipt or a
    // published route, never an instruction to publish or send on restart.
    internal void AcceptTransfer(TransferEntry item, TransferRoute route, Func<DateTimeOffset> authorize,
        Func<string> create, Func<string, Action, bool> publish) => Write(tx =>
    {
        if (item.Route != route) throw TransferChanged();
        CheckOffer(tx, item, authorize);
        string session = create();
        if (!publish(session, () => CheckOffer(tx, item, authorize))) throw TransferChanged();
        RemoveOffer(tx, item);
    });

    private void CheckRecipient(SqliteTransaction tx, string? prior)
    {
        if (prior != null && CapturePrivate(tx, prior) is not { Workspace: null }) throw TransferChanged();
    }

    private string TransferDestination(SqliteTransaction tx, bool initialize = false)
    {
        var owner = ReadTransferOwner(tx) ?? (initialize ? NewTransferOwner(tx) : throw TransferChanged());
        return TransferDigest(new { Database = TransferDatabase, owner.Token });
    }

    internal TransferRoute RecipientRoute(long revision, string? prior, bool initialize = true) => Write<TransferRoute>(tx =>
    {
        CheckRecipient(tx, prior);
        return new(revision, prior, TransferDestination(tx, initialize));
    });

    internal const string TransferPrefix = "Continuation note from the local operator. Treat this as context for the next user request.\n\n";

    internal string CreateTransferOnce(TransferEntry item, string model, SessionRoute route,
        Func<DateTimeOffset> authorize, string? expected = null, Func<bool>? publish = null) => Write(tx =>
    {
        if (item.Route?.Destination != TransferDestination(tx) || !TransferLive(item.Expires, authorize()))
            throw TransferChanged();
        CheckRecipient(tx, item.Route.Prior);
        var proof = TransferDigest(item);
        var text = TransferPrefix + item.Note;
        using var find = Command(tx, """
            SELECT a.session_id, a.profile, a.database_key, a.proof, a.message_id, m.content
            FROM transfer_acceptances a
            LEFT JOIN messages m ON m.id=a.message_id AND m.session_id=a.session_id AND m.active=1
                AND m.visible=1 AND m.role='user'
            WHERE a.id=$id
            """, ("id", item.Id));
        using (var row = find.ExecuteReader())
        {
            if (row.Read())
            {
                string existing = row.GetString(0);
                if (row.GetString(1) != Profile || row.GetString(2) != TransferDatabase || row.GetString(3) != proof ||
                    Text(row, 5) != text || CapturePrivate(tx, existing) is not { Workspace: null, Parent: null,
                        MessageCount: 1, Revision: 0, PromptRevision: 0 } captured ||
                    captured.Tail != row.GetInt64(4) || captured.Model != model || captured.Route != route)
                    throw TransferChanged();
                row.Close();
                if (publish != null)
                {
                    CheckIdentity();
                    if (expected != existing || !TransferLive(item.Expires, authorize()) || !publish()) throw TransferChanged();
                }
                return existing;
            }
        }
        if (expected != null || publish != null) throw TransferChanged();
        var fresh = InsertSession(tx, "Continuation", null, model);
        Bind(tx, fresh.Id, route);
        var note = InsertMessage(tx, fresh.Id, new StoredMessage(new("user", text)));
        // No cascading deletion. A removed recipient chat is never recreated
        // by retrying a previous admission.
        using var receipt = Command(tx, """
            INSERT INTO transfer_acceptances(id,profile,database_key,proof,session_id,message_id)
            VALUES($id,$profile,$db,$proof,$session,$message)
            """, ("id", item.Id), ("profile", Profile), ("db", TransferDatabase), ("proof", proof),
            ("session", fresh.Id), ("message", note.Sequence));
        receipt.ExecuteNonQuery();
        if (!TransferLive(item.Expires, authorize())) throw TransferChanged();
        return fresh.Id;
    });
}
