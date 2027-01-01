using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

/// <summary>Private completions reviewed on one open profile, across all unarchived chats.</summary>
public sealed class UnreadReview
{
    internal SessionStore Owner { get; }
    internal IReadOnlyList<(string Id, long Sequence)> Items { get; }
    public int Count => Items.Count;

    internal UnreadReview(SessionStore owner, IReadOnlyList<(string, long)> items)
    {
        Owner = owner;
        Items = items;
    }
}

public sealed partial class SessionStore
{
    private static void UnreadSchema(SqliteTransaction tx)
    {
        // Start empty on upgrade. Imported history, branches and portable
        // restores copy transcripts without manufacturing new completions.
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS unread_completions (
                session_id TEXT PRIMARY KEY NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                message_id INTEGER UNIQUE NOT NULL REFERENCES messages(id) ON DELETE CASCADE
            ) STRICT;
            CREATE TRIGGER IF NOT EXISTS drop_shared_completion AFTER INSERT ON api_managed BEGIN
                DELETE FROM unread_completions WHERE session_id=new.session_id;
            END;
            CREATE TRIGGER IF NOT EXISTS drop_archived_completion AFTER UPDATE OF archived ON sessions
            WHEN new.archived=1 BEGIN
                DELETE FROM unread_completions WHERE session_id=new.id;
            END;
            """);
        schema.ExecuteNonQuery();
    }

    private static bool CompletedReply(ChatMessage row) =>
        row is { Role: "assistant", IsError: false, ToolCalls: not { Count: > 0 } } &&
        !string.IsNullOrWhiteSpace(row.Content);

    // Only called while committing a new visible reply to this profile's transcript.
    private void RecordCompletion(SqliteTransaction tx, string id, ChatMessage reply)
    {
        using var save = Command(tx, """
            INSERT INTO unread_completions(session_id, message_id)
            SELECT id, $sequence FROM sessions
            WHERE id=$id AND profile=$profile AND archived=0 AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=$id)
            ON CONFLICT(session_id) DO UPDATE SET message_id=excluded.message_id
            """, ("id", id), ("sequence", reply.Sequence), ("profile", Profile));
        save.ExecuteNonQuery();
    }

    private const string PrivateCompletions = """
        SELECT u.session_id,u.message_id FROM unread_completions u JOIN sessions s ON s.id=u.session_id
        WHERE s.profile=$profile AND s.archived=0 AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=u.session_id)
        """;

    public long? UnreadCompletion(string id) => Read<long?>(tx =>
    {
        using var select = Command(tx, PrivateCompletions + " AND u.session_id=$id", ("profile", Profile), ("id", id));
        using var row = select.ExecuteReader();
        return row.Read() ? row.GetInt64(1) : null;
    });

    public UnreadReview ReviewUnread() => Read(tx =>
    {
        using var select = Command(tx, PrivateCompletions, ("profile", Profile));
        using var rows = select.ExecuteReader();
        var items = new List<(string, long)>();
        while (rows.Read()) items.Add((rows.GetString(0), rows.GetInt64(1)));
        return new UnreadReview(this, items.AsReadOnly());
    });

    public bool MarkCompletionRead(string id, long sequence) => Write(tx => ClearCompletion(tx, id, sequence));

    public int MarkAllRead(UnreadReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (review.Owner != this) throw new InvalidOperationException("Review unread replies in this profile again.");
        return Write(tx =>
        {
            int marked = 0;
            foreach (var (id, sequence) in review.Items)
                if (ClearCompletion(tx, id, sequence)) marked++;
            return marked;
        });
    }

    private bool ClearCompletion(SqliteTransaction tx, string id, long sequence)
    {
        using var remove = Command(tx, """
            DELETE FROM unread_completions WHERE session_id=$id AND message_id=$sequence
                AND EXISTS(SELECT 1 FROM sessions WHERE id=$id AND profile=$profile AND archived=0)
                AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=$id)
            """, ("id", id), ("sequence", sequence), ("profile", Profile));
        return remove.ExecuteNonQuery() == 1;
    }
}
