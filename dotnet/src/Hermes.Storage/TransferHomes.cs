using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed record TransferPeer(string Bot, string Sender, string Chat, string? Topic, string Journal)
{
    public override string ToString() => "Private Telegram peer";
}

internal sealed record TransferHome(string Id, string Profile, TransferPeer Peer, long Revision,
    string Authority, DateTimeOffset? Expires = null)
{
    public override string ToString() => "Local Telegram destination";
}

internal sealed record TransferState(TransferHome? Home, IReadOnlyList<TransferHome> Candidates, TransferEntry? Offer);

public sealed partial class SessionStore
{
    // Private to the local conversations.db. In particular these tables are
    // deliberately absent from the portable conversation projection.
    private static void TransferSchema(SqliteTransaction tx)
    {
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS transfer_profiles(
                profile TEXT PRIMARY KEY NOT NULL, database_key TEXT NOT NULL, token TEXT NOT NULL,
                stamp TEXT NOT NULL, revision INTEGER NOT NULL CHECK(revision>=0),
                home_id TEXT, bot TEXT, sender TEXT, chat TEXT, topic TEXT, journal TEXT,
                CHECK(home_id IS NULL OR (bot IS NOT NULL AND sender IS NOT NULL AND chat IS NOT NULL AND journal IS NOT NULL))
            ) STRICT, WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS transfer_candidates(
                id TEXT PRIMARY KEY NOT NULL,
                profile TEXT NOT NULL REFERENCES transfer_profiles(profile) ON DELETE CASCADE,
                action_id TEXT NOT NULL, bot TEXT NOT NULL, sender TEXT NOT NULL, chat TEXT NOT NULL,
                topic TEXT, journal TEXT NOT NULL, expires INTEGER NOT NULL, UNIQUE(profile,action_id)
            ) STRICT, WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS transfer_offers(
                profile TEXT PRIMARY KEY NOT NULL REFERENCES transfer_profiles(profile) ON DELETE CASCADE,
                id TEXT NOT NULL UNIQUE, home_id TEXT NOT NULL, revision INTEGER NOT NULL,
                session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                title TEXT NOT NULL, source_proof TEXT NOT NULL,
                note TEXT NOT NULL CHECK(octet_length(note) BETWEEN 1 AND 4096),
                expires INTEGER NOT NULL, proof TEXT NOT NULL,
                route_revision INTEGER, prior_session TEXT, destination TEXT,
                approved INTEGER NOT NULL CHECK(approved>0), pulled INTEGER,
                CHECK((route_revision IS NULL)=(pulled IS NULL)), CHECK(pulled IS NULL OR pulled>=approved)
            ) STRICT, WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS transfer_acceptances(
                id TEXT PRIMARY KEY NOT NULL, profile TEXT NOT NULL, database_key TEXT NOT NULL,
                proof TEXT NOT NULL, session_id TEXT NOT NULL UNIQUE, message_id INTEGER NOT NULL
            ) STRICT, WITHOUT ROWID;
            """);
        schema.ExecuteNonQuery();
    }

    private static string TransferDigest(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static InvalidOperationException TransferChanged() =>
        new("The private destination, conversation or handoff changed or expired. Review it again.");

    private sealed record TransferOwner(string Token, long Revision, TransferHome? Home);

    private string TransferDatabase => _databasePath == null ? throw TransferChanged() :
        TransferDigest(new { Profile, Path = _databasePath, Identity = RetentionDatabase });

    // A copy must match both physical files, their protected marker and the
    // exact profile location. Opening a profile alone never grants authority.
    private TransferOwner? ReadTransferOwner(SqliteTransaction tx)
    {
        using var select = Command(tx, """
            SELECT token,stamp,revision,home_id,bot,sender,chat,topic,journal FROM transfer_profiles
            WHERE profile=$profile AND database_key=$db
            """, ("profile", Profile), ("db", TransferDatabase));
        using var row = select.ExecuteReader();
        if (!row.Read()) return null;
        string token = row.GetString(0);
        try
        {
            using var proof = new LifetimeFile(_databasePath + ".transfer", _identity, token, false, false, row.GetString(1));
            proof.Recheck();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        long revision = row.GetInt64(2);
        return new(token, revision, row.IsDBNull(3) ? null : new(row.GetString(3), Profile,
            new(row.GetString(4), row.GetString(5), row.GetString(6), Text(row, 7), row.GetString(8)), revision, token));
    }

    private TransferOwner NewTransferOwner(SqliteTransaction tx)
    {
        string token = Guid.NewGuid().ToString("N");
        using var proof = new LifetimeFile(_databasePath + ".transfer", _identity, token, true, true);
        using var create = Command(tx, """
            DELETE FROM transfer_profiles WHERE profile=$profile;
            INSERT INTO transfer_profiles(profile,database_key,token,stamp,revision)
                VALUES($profile,$db,$token,$stamp,0);
            """, ("profile", Profile), ("db", TransferDatabase), ("token", token), ("stamp", proof.Stamp));
        create.ExecuteNonQuery();
        return new(token, 0, null);
    }

    private static bool TransferLive(DateTimeOffset expires, DateTimeOffset now) =>
        expires > now && expires - now <= TimeSpan.FromMinutes(15);

    private IReadOnlyList<TransferHome> HomeCandidates(SqliteTransaction tx, TransferOwner owner, DateTimeOffset now)
    {
        using var select = Command(tx, """
            SELECT id,bot,sender,chat,topic,expires,journal FROM transfer_candidates WHERE profile=$profile
            AND expires>$now ORDER BY expires DESC,id LIMIT 16
            """, ("profile", Profile), ("now", now.UtcTicks));
        using var row = select.ExecuteReader();
        var result = new List<TransferHome>();
        while (row.Read())
        {
            var expiry = Utc(row.GetInt64(5));
            if (TransferLive(expiry, now)) result.Add(new(row.GetString(0), Profile,
                new(row.GetString(1), row.GetString(2), row.GetString(3), Text(row, 4), row.GetString(6)), owner.Revision, owner.Token, expiry));
        }
        return result.AsReadOnly();
    }

    internal TransferState Transfers(DateTimeOffset now) => Read<TransferState>(tx =>
    {
        var owner = ReadTransferOwner(tx);
        if (owner == null) return new(null, [], null);
        return new(owner.Home, HomeCandidates(tx, owner, now),
            owner.Home == null ? null : ReadOffer(tx, owner.Home, now));
    });

    internal TransferHome StageHome(TransferPeer peer, string action, Func<DateTimeOffset> authorize) => Write(tx =>
    {
        var now = authorize();
        var owner = ReadTransferOwner(tx) ?? NewTransferOwner(tx);
        using var prune = Command(tx, "DELETE FROM transfer_candidates WHERE profile=$profile AND expires<=$now",
            ("profile", Profile), ("now", now.UtcTicks));
        prune.ExecuteNonQuery();
        using var stage = Command(tx, """
            INSERT INTO transfer_candidates(id,profile,action_id,bot,sender,chat,topic,journal,expires)
            SELECT $id,$profile,$action,$bot,$sender,$chat,$topic,$journal,$expires
            WHERE (SELECT COUNT(*) FROM transfer_candidates WHERE profile=$profile)<16
            ON CONFLICT(profile,action_id) DO NOTHING;
            SELECT id FROM transfer_candidates WHERE profile=$profile AND action_id=$action;
            """, ("id", Guid.NewGuid().ToString("N")), ("profile", Profile), ("action", action),
            ("bot", peer.Bot), ("sender", peer.Sender), ("chat", peer.Chat), ("topic", peer.Topic), ("journal", peer.Journal),
            ("expires", now.AddMinutes(15).UtcTicks));
        var id = stage.ExecuteScalar() as string;
        return HomeCandidates(tx, owner, authorize()).SingleOrDefault(c => c.Id == id && c.Peer == peer)
            ?? throw TransferChanged();
    });

    internal TransferHome PinHome(TransferHome candidate, Func<DateTimeOffset> authorize) => Write(tx =>
    {
        var owner = ReadTransferOwner(tx) ?? throw TransferChanged();
        if (!HomeCandidates(tx, owner, authorize()).Contains(candidate)) throw TransferChanged();
        ChangeHome(tx, owner, candidate);
        if (candidate.Expires == null || !TransferLive(candidate.Expires.Value, authorize())) throw TransferChanged();
        return candidate with { Revision = checked(owner.Revision + 1), Expires = null };
    });

    internal void RevokeHome(TransferHome home) => Write(tx =>
    {
        var owner = ReadTransferOwner(tx);
        if (owner?.Home != home) throw TransferChanged();
        ChangeHome(tx, owner, null);
    });

    private void ChangeHome(SqliteTransaction tx, TransferOwner owner, TransferHome? home)
    {
        using var change = Command(tx, """
            UPDATE transfer_profiles SET revision=revision+1,home_id=$id,bot=$bot,sender=$sender,chat=$chat,topic=$topic,journal=$journal
            WHERE profile=$profile AND token=$token AND revision=$revision
            """, ("id", home?.Id), ("bot", home?.Peer.Bot), ("sender", home?.Peer.Sender),
            ("chat", home?.Peer.Chat), ("topic", home?.Peer.Topic),
            ("journal", home?.Peer.Journal), ("profile", Profile),
            ("token", owner.Token), ("revision", owner.Revision));
        if (change.ExecuteNonQuery() != 1) throw TransferChanged();
        using var clear = Command(tx, """
            DELETE FROM transfer_candidates WHERE profile=$profile;
            DELETE FROM transfer_offers WHERE profile=$profile;
            """, ("profile", Profile));
        clear.ExecuteNonQuery();
    }
}
