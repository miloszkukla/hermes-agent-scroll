using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    internal LibraryItem StageLibraryItem(string sessionId, string origin, LibraryMode expected, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(payload);
        if (origin is not ("chat" or "learn" or "review")) throw new ArgumentOutOfRangeException(nameof(origin));
        if (payload.Length is 0 or > LibraryPayload.Maximum) throw InvalidPlan();
        var copy = payload.ToArray();
        if (!LibraryPayload.Valid(expected.Area, copy)) throw InvalidPlan();
        return Write(tx =>
        {
            CheckMode(tx, expected);
            if (!expected.Enabled) throw new InvalidOperationException("Library review is disabled for this area.");
            CheckLibraryParent(tx, sessionId);
            using var total = Command(tx, """
                SELECT count(*),coalesce(sum(octet_length(payload)),0) FROM library_inbox
                WHERE profile=$profile AND status<3
                """, ("profile", Profile));
            using (var row = total.ExecuteReader())
            {
                if (!row.Read() || row.GetInt64(0) >= LibraryActiveLimit || row.GetInt64(1) > LibraryByteLimit - copy.Length)
                    throw new InvalidOperationException("The private library inbox is full. Resolve existing entries first.");
            }

            var now = DateTimeOffset.UtcNow;
            var item = new LibraryItem(Guid.NewGuid().ToString("N"), expected.Area, sessionId, origin,
                LibraryStatus.Pending, now, now, copy.Length);
            using var insert = Command(tx, """
                INSERT INTO library_inbox(id,profile,session_id,area,origin,status,created,updated,payload,checksum)
                VALUES($id,$profile,$session,$area,$origin,0,$now,$now,$payload,$checksum)
                """, ("id", item.Id), ("profile", Profile), ("session", sessionId), ("area", item.Area),
                ("origin", origin), ("now", now.UtcTicks), ("payload", copy),
                ("checksum", LibraryPayload.Checksum(Profile, item, copy)));
            insert.ExecuteNonQuery();
            return item;
        });
    }

    private static InvalidDataException InvalidPlan() => new("This library proposal is invalid, damaged or too large.");
    private static InvalidOperationException StaleLibraryReview() =>
        new("The selected library proposal changed. Read the current entry before deciding.");

    private LibraryReview CheckReview(SqliteTransaction tx, LibraryReview reviewed)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        var current = ReadLibraryItem(tx, reviewed.Item.Id);
        if (current == null || !reviewed.Matches(current)) throw StaleLibraryReview();
        return current;
    }

    internal LibraryClaim ClaimLibraryItem(LibraryReview reviewed)
    {
        LifetimeLease? lifetime = null;
        try
        {
            return Write(tx =>
            {
                var current = CheckReview(tx, reviewed);
                if (current.Item.Status != LibraryStatus.Pending) throw StaleLibraryReview();
                if (current.Corrupt) throw InvalidPlan();
                CheckLibraryParent(tx, current.Item.SessionId);
                string ticket = Guid.NewGuid().ToString("N");
                lifetime = CreateLifetime(tx, ticket, MarkerKind.Library);
                var claimed = ChangeLibraryItem(tx, current.Item, LibraryStatus.Applying, ticket: ticket);
                return new LibraryClaim(this, claimed, current.Payload, ticket, lifetime);
            });
        }
        catch
        {
            lifetime?.Dispose();
            throw;
        }
    }

    internal LibraryItem FinishLibraryItem(LibraryClaim claim, LibraryStatus outcome)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (outcome is not (LibraryStatus.Applied or LibraryStatus.Conflict or LibraryStatus.Interrupted))
            throw new ArgumentOutOfRangeException(nameof(outcome));
        return claim.Finish(this, ticket => Write(tx =>
        {
            var current = ReadLibraryItem(tx, claim.Item.Id);
            if (current == null || current.Item != claim.Item || current.Corrupt ||
                !current.Payload.AsSpan().SequenceEqual(claim.Payload.AsSpan())) throw StaleLibraryReview();
            return ChangeLibraryItem(tx, current.Item, outcome, expectedTicket: ticket);
        }));
    }

    internal LibraryItem RejectLibraryItem(LibraryReview reviewed) => Write(tx =>
    {
        var current = CheckReview(tx, reviewed);
        var status = current.Item.Status switch
        {
            LibraryStatus.Pending => LibraryStatus.Rejected,
            LibraryStatus.Interrupted => LibraryStatus.Dismissed,
            _ => throw StaleLibraryReview()
        };
        return ChangeLibraryItem(tx, current.Item, status);
    });

    private LibraryItem ChangeLibraryItem(SqliteTransaction tx, LibraryItem item, LibraryStatus status,
        string? expectedTicket = null, string? ticket = null)
    {
        var now = Utc(Math.Max(DateTimeOffset.UtcNow.UtcTicks, item.UpdatedAt.UtcTicks + 1));
        bool keep = status < LibraryStatus.Applied;
        using var update = Command(tx, """
            UPDATE library_inbox SET status=$next,updated=$now,ticket=$ticket,
                payload=CASE WHEN $keep THEN payload END,checksum=CASE WHEN $keep THEN checksum END
            WHERE profile=$profile AND id=$id AND session_id=$session AND status=$prior AND updated=$old
                AND ticket IS $expected
            """, ("profile", Profile), ("id", item.Id), ("session", item.SessionId), ("prior", (int)item.Status),
            ("old", item.UpdatedAt.UtcTicks), ("expected", expectedTicket), ("next", (int)status),
            ("now", now.UtcTicks), ("ticket", ticket), ("keep", keep));
        if (update.ExecuteNonQuery() != 1) throw StaleLibraryReview();
        if (!keep)
        {
            using var trim = Command(tx, """
                DELETE FROM library_inbox WHERE seq IN (
                    SELECT seq FROM library_inbox WHERE profile=$profile AND status>=3
                    ORDER BY updated DESC,seq DESC LIMIT -1 OFFSET $max)
                """, ("profile", Profile), ("max", LibraryHistory));
            trim.ExecuteNonQuery();
        }
        return item with { Status = status, UpdatedAt = now, Bytes = keep ? item.Bytes : 0 };
    }
}
