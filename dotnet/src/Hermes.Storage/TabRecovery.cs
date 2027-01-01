using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed record ArchivedSelection(SessionStore Owner, string Id, DateTimeOffset CreatedAt, long Revision);

public sealed partial class SessionStore
{
    // Both archive transitions and changes to a chat's identity invalidate the
    // revision. Never infer a revision from a title, an update time or a draft.
    private bool ArchiveMatches(SqliteTransaction tx, ArchivedSelection selected, bool archived)
    {
        if (selected.Owner != this || selected.Revision <= 0) return false;
        using var select = Command(tx, $"""
            SELECT 1 FROM sessions s JOIN selection_revisions r ON r.session_id=s.id
            WHERE {PrivateScope} AND s.id=$id AND s.created=$created
                AND s.archived=$archived AND r.revision=$revision
            """, ("profile", Profile), ("id", selected.Id), ("created", selected.CreatedAt.UtcTicks),
            ("archived", archived), ("revision", selected.Revision));
        return select.ExecuteScalar() != null;
    }

    internal ArchivedSelection ArchiveSelected(ChatSelection selected) => Write(tx =>
    {
        VerifySelection(tx, selected);
        ArchiveInteractive(tx, selected.Id, true);
        var saved = new ArchivedSelection(this, selected.Id, selected.CreatedAt, checked(selected.Revision + 1));
        if (!ArchiveMatches(tx, saved, true))
            throw new InvalidOperationException("The archive could not be verified. No changes were saved.");
        return saved;
    });

    internal bool TryUndoArchive(ArchivedSelection selected) => Write(tx =>
    {
        if (!ArchiveMatches(tx, selected, true)) return false;
        ArchiveInteractive(tx, selected.Id, false);
        if (!ArchiveMatches(tx, selected with { Revision = checked(selected.Revision + 1) }, false))
            throw new InvalidOperationException("The restore could not be verified. No changes were saved.");
        return true;
    });
}
