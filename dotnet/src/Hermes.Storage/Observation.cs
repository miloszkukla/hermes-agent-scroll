using Hermes.Core;

namespace Hermes.Storage;

/// <summary>A chat and its visible changes from one committed database snapshot.</summary>
public sealed record SessionObservation(SessionInfo Session, IReadOnlyList<ChatMessage> Messages,
    long LastSequence, bool Reset);

public sealed partial class SessionStore
{
    /// <summary>A cache marker valid only on this handle. Catches changes from this process and other writers.</summary>
    public (long Local, long External) ChangeMarker() => Read(tx =>
    {
        using var check = Command(tx, "SELECT total_changes(),data_version FROM pragma_data_version");
        using var row = check.ExecuteReader();
        row.Read();
        return (row.GetInt64(0), row.GetInt64(1));
    });

    /// <summary>
    /// Start at zero, then pass the last visible sequence returned for this chat.
    /// Reset replaces the caller's transcript if a positive cursor is no longer visible here.
    /// A missing or out-of-profile conversation returns null.
    /// </summary>
    public SessionObservation? Observe(string id, long afterSequence = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterSequence);
        return Read<SessionObservation?>(tx =>
        {
            var session = Get(tx, id);
            if (session == null) return null;

            long cursor = afterSequence;
            if (cursor > 0)
            {
                using var check = Command(tx, """
                    SELECT 1 FROM messages WHERE session_id=$id AND visible=1 AND id=$cursor
                    """, ("id", id), ("cursor", cursor));
                if (check.ExecuteScalar() == null) cursor = 0;
            }

            // Restrict the indexed scan before Rows deserializes payloads. Compaction
            // leaves visible IDs intact, even if a replay summary shares their position.
            string filter = FormattableString.Invariant($"m.visible=1 AND m.id>{cursor}");
            var changes = Rows(tx, id, filter).Select(row => row.Message).ToArray();
            long last = changes.Length == 0 ? cursor : changes[^1].Sequence;
            return new(session, changes, last, cursor != afterSequence);
        });
    }
}
