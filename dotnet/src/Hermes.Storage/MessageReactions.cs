using System.Runtime.CompilerServices;
using System.Text.Json;
using Hermes.Context;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

/// <summary>A profile preference reviewed on a specific open database handle.</summary>
public sealed class ReactionMode
{
    internal object Owner { get; }
    internal long Revision { get; }
    public bool Enabled { get; }

    internal ReactionMode(object owner, bool enabled, long revision) =>
        (Owner, Enabled, Revision) = (owner, enabled, revision);
}

/// <summary>An immutable local choice. No message content, attachment or provider data is retained.</summary>
public sealed class MessageReaction
{
    internal ReactionMode Mode { get; }
    internal string SessionId { get; }
    internal long Origin { get; }
    internal long Revision { get; }
    public long Sequence { get; }
    public string? Emoji { get; }
    public bool CanChange { get; }

    public bool SameSnapshot(MessageReaction? other) => other != null && other.Mode.Owner == Mode.Owner &&
        other.SessionId == SessionId && other.Sequence == Sequence && other.Origin == Origin &&
        other.Mode.Revision == Mode.Revision && other.Revision == Revision && other.CanChange == CanChange;

    internal MessageReaction(ReactionMode mode, string id, long origin, long sequence, string? emoji,
        long revision, bool archived)
    {
        Mode = mode;
        SessionId = id;
        Origin = origin;
        Sequence = sequence;
        Emoji = emoji;
        Revision = revision;
        CanChange = mode.Enabled && !archived;
    }
}

public sealed partial class SessionStore
{
    // A row number is unique only inside one database. Attach the exact issuing store,
    // chat and transcript generation without adding UI fields to ChatMessage or exports.
    private sealed record ReactionOrigin(string Id, long Revision);
    private readonly ConditionalWeakTable<ChatMessage, ReactionOrigin> _reactionOrigins = new();
    private readonly object _reactionOwner = new();

    private static void ReactionSchema(SqliteTransaction tx)
    {
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS reaction_preferences (
                profile TEXT PRIMARY KEY NOT NULL,
                enabled INTEGER NOT NULL CHECK(enabled IN (0,1)),
                revision INTEGER NOT NULL CHECK(revision>0)
            ) STRICT, WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS message_reactions (
                message_id INTEGER PRIMARY KEY REFERENCES messages(id) ON DELETE CASCADE,
                emoji TEXT CHECK(emoji IN ('❤️','👍','👎','😂','‼️','❓')),
                revision INTEGER NOT NULL CHECK(revision>0)
            ) STRICT;
            CREATE TRIGGER IF NOT EXISTS drop_shared_reactions AFTER INSERT ON api_managed BEGIN
                DELETE FROM message_reactions WHERE message_id IN (SELECT id FROM messages WHERE session_id=new.session_id);
            END;
            CREATE TRIGGER IF NOT EXISTS drop_replaced_reaction
            AFTER UPDATE OF session_id,id,role,content,timestamp,tool_calls,tool_call_id,tool_name,
                is_error,attachments,reasoning,visible,summary_for ON messages BEGIN
                DELETE FROM message_reactions WHERE message_id=old.id;
            END;
            """);
        schema.ExecuteNonQuery();
    }

    private void TrackReactionRows(SqliteTransaction tx, string id, IReadOnlyList<ChatMessage> messages)
    {
        ReactionOrigin? origin = null;
        foreach (var row in messages)
        {
            if (row is not { Role: "user" or "assistant", Sequence: > 0, IsError: false, ToolCallId: null } ||
                row.ToolCalls is { Count: > 0 } || row.Role == "user" && StandingGoalPrompt.IsAutomatic(row.Content)) continue;
            origin ??= new(id, SideRevision(tx, id));
            _reactionOrigins.Add(row, origin);
        }
    }

    private static InvalidOperationException ReactionChanged() =>
        new("The message or reaction changed. Reopen the chat or picker before trying again.");

    public ReactionMode ReadReactionMode() => Read(ReadReactionMode);

    private ReactionMode ReadReactionMode(SqliteTransaction tx)
    {
        using var command = Command(tx, "SELECT enabled,revision FROM reaction_preferences WHERE profile=$profile",
            ("profile", Profile));
        using var row = command.ExecuteReader();
        return row.Read() ? new(_reactionOwner, row.GetBoolean(0), row.GetInt64(1)) : new(_reactionOwner, false, 0);
    }

    public ReactionMode SetReactionMode(ReactionMode expected, bool enabled) => Write(tx =>
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.Owner != _reactionOwner) throw ReactionChanged();
        var current = ReadReactionMode(tx);
        if (current.Enabled == enabled) return current;
        if (expected.Revision != current.Revision) throw ReactionChanged();
        using var save = Command(tx, """
            INSERT INTO reaction_preferences(profile,enabled,revision) VALUES($profile,$enabled,1)
            ON CONFLICT(profile) DO UPDATE SET enabled=excluded.enabled,revision=revision+1
            """, ("profile", Profile), ("enabled", enabled));
        save.ExecuteNonQuery();
        return ReadReactionMode(tx);
    });

    /// <summary>Look up full visible rows issued by HistoryPage, HistoryAround, Message or Append on this handle.</summary>
    public IReadOnlyDictionary<long, MessageReaction> ReadReactions(string id, IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count > 512) throw new ArgumentOutOfRangeException(nameof(messages));
        return Read(tx =>
        {
            long origin = SideRevision(tx, id);
            var ids = new HashSet<long>();
            foreach (var message in messages)
                if (_reactionOrigins.TryGetValue(message, out var from) && from.Id == id && from.Revision == origin)
                    ids.Add(message.Sequence);
            return Reactions(tx, id, origin, ids);
        });
    }

    private Dictionary<long, MessageReaction> Reactions(SqliteTransaction tx, string id, long origin, HashSet<long> ids)
    {
        var result = new Dictionary<long, MessageReaction>();
        if (ids.Count == 0) return result;
        var mode = ReadReactionMode(tx);
        using var command = Command(tx, """
            SELECT m.id,r.emoji,COALESCE(r.revision,0),s.archived
            FROM messages m JOIN sessions s ON s.id=m.session_id
            LEFT JOIN message_reactions r ON r.message_id=m.id
            WHERE s.id=$id AND s.profile=$profile AND m.visible=1 AND m.summary_for IS NULL
                AND m.id IN (SELECT value FROM json_each($ids)) AND m.role IN ('user','assistant') AND m.is_error=0
                AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id)
                AND NOT EXISTS(SELECT 1 FROM interrupted_messages WHERE message_id=m.id)
            """, ("id", id), ("profile", Profile), ("ids", JsonSerializer.Serialize(ids)));
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            long sequence = rows.GetInt64(0);
            string? emoji = rows.IsDBNull(1) ? null : rows.GetString(1);
            result.Add(sequence, new(mode, id, origin, sequence, emoji, rows.GetInt64(2), rows.GetBoolean(3)));
        }
        return result;
    }

    /// <summary>Set an absolute choice. A cleared row keeps its revision to guard a stale add/remove/add sequence.</summary>
    public MessageReaction SetReaction(MessageReaction expected, string? desired) => Write(tx =>
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (desired is not (null or "❤️" or "👍" or "👎" or "😂" or "‼️" or "❓"))
            throw new ArgumentException("Choose one of the six quick reactions.", nameof(desired));
        if (expected.Mode.Owner != _reactionOwner || !expected.CanChange ||
            expected.Origin != SideRevision(tx, expected.SessionId)) throw ReactionChanged();

        var current = Reactions(tx, expected.SessionId, expected.Origin, [expected.Sequence]).GetValueOrDefault(expected.Sequence);
        if (current == null || !current.CanChange || expected.Mode.Revision != current.Mode.Revision)
            throw ReactionChanged();
        if (current.Emoji == desired) return current;
        if (expected.Revision != current.Revision) throw ReactionChanged();
        using var save = Command(tx, """
            INSERT INTO message_reactions(message_id,emoji,revision) VALUES($sequence,$emoji,1)
            ON CONFLICT(message_id) DO UPDATE SET emoji=excluded.emoji,revision=revision+1
            """, ("sequence", current.Sequence), ("emoji", desired));
        save.ExecuteNonQuery();
        return new MessageReaction(current.Mode, current.SessionId, current.Origin, current.Sequence, desired,
            checked(current.Revision + 1), false);
    });
}
