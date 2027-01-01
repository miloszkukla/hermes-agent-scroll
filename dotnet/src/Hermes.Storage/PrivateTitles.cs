using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    public static string ValidateTitle(string value) => SessionTitles.Validate(value);

    // Keep intent separate from the human-readable value. The literal title "New chat"
    // is valid and must survive the first message even when it comes from a held queue.
    private static void TitleSchema(SqliteTransaction tx)
    {
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS explicit_titles (
                session_id TEXT PRIMARY KEY NOT NULL REFERENCES sessions(id) ON DELETE CASCADE
            ) STRICT, WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS selection_revisions (
                session_id TEXT PRIMARY KEY NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                revision INTEGER NOT NULL
            ) STRICT, WITHOUT ROWID;
            CREATE TRIGGER IF NOT EXISTS stale_session_selection
            AFTER UPDATE OF title,model,workspace,pinned,archived,parent ON sessions
            WHEN old.title IS NOT new.title OR old.model IS NOT new.model OR old.workspace IS NOT new.workspace
                OR old.pinned<>new.pinned OR old.archived<>new.archived OR old.parent IS NOT new.parent BEGIN
                INSERT INTO selection_revisions(session_id,revision) VALUES(old.id,1)
                ON CONFLICT(session_id) DO UPDATE SET revision=revision+1;
            END;
            """);
        schema.ExecuteNonQuery();
    }

    private static void MarkTitle(SqliteTransaction tx, string id)
    {
        using var mark = Command(tx, "INSERT OR IGNORE INTO explicit_titles(session_id) VALUES($id)", ("id", id));
        mark.ExecuteNonQuery();
    }

    private void Rename(SqliteTransaction tx, string id, string title)
    {
        using var update = Command(tx, "UPDATE sessions SET title=$title WHERE id=$id AND profile=$profile",
            ("title", title), ("id", id), ("profile", Profile));
        if (update.ExecuteNonQuery() != 1) throw Missing();
        MarkTitle(tx, id);
    }

    private const string PrivateScope = """
        s.profile=$profile AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id)
        """;
    private const string Named = """
        (s.title NOT IN ('New chat','Local model') OR EXISTS(SELECT 1 FROM explicit_titles WHERE session_id=s.id)
            OR EXISTS(SELECT 1 FROM messages WHERE session_id=s.id AND visible=1))
        """;

    private string? PrivateNameOwner(SqliteTransaction tx, string title, string? except = null, bool unique = true)
    {
        using var select = Command(tx, $"""
            SELECT s.id FROM sessions s WHERE {PrivateScope} AND s.id IS NOT $except
                AND {Named} AND s.title=$title COLLATE chat_title LIMIT 2
            """, ("profile", Profile), ("except", except), ("title", title));
        using var row = select.ExecuteReader();
        if (!row.Read()) return null;
        string id = row.GetString(0);
        if (unique && row.Read()) throw AmbiguousSession();
        return id;
    }

    private void SuggestTitle(SqliteTransaction tx, string id, string suggestion)
    {
        using var first = Command(tx, """
            SELECT EXISTS(SELECT 1 FROM api_managed WHERE session_id=$id)
            FROM sessions WHERE id=$id AND profile=$profile AND title IN ('New chat','Local model')
                AND NOT EXISTS (SELECT 1 FROM explicit_titles WHERE session_id=$id)
                AND NOT EXISTS (SELECT 1 FROM messages WHERE session_id=$id)
            """, ("id", id), ("profile", Profile));
        if (first.ExecuteScalar() is not long api) return;
        var title = CleanTitle(suggestion);
        if (api == 0 && PrivateNameOwner(tx, title, id, unique: false) != null)
            title = BranchTitle(tx, title);
        using var update = Command(tx, "UPDATE sessions SET title=$title WHERE id=$id", ("title", title), ("id", id));
        update.ExecuteNonQuery();
    }

    private string AvailableTitle(SqliteTransaction tx, string name, string? except = null)
    {
        var title = ValidateTitle(name);
        if (PrivateNameOwner(tx, title, except) != null)
            throw new ArgumentException("Another private chat already has this title. Choose a different name.");
        return title;
    }

    internal SessionInfo CreatePrivate(string? title, string? workspace, string? model, SessionRoute route,
        string? draft = null, bool openExisting = false, bool interactive = false) => Write(tx =>
    {
        if (title != null)
        {
            title = ValidateTitle(title);
            if (openExisting && PrivateNameOwner(tx, title) is { } id)
            {
                var existing = Require(tx, id);
                if (existing.Archived) throw new InvalidOperationException("Restore this archived chat before opening it.");
                return existing;
            }
            if (!openExisting) AvailableTitle(tx, title);
        }
        var chat = InsertSession(tx, title ?? "New chat", workspace, model);
        if (title != null) MarkTitle(tx, chat.Id);
        Bind(tx, chat.Id, route);
        if (interactive) RecordInteractive(tx, chat);
        if (string.IsNullOrEmpty(draft)) return chat;
        using var save = Command(tx, "UPDATE sessions SET draft=$draft WHERE id=$id", ("draft", draft), ("id", chat.Id));
        if (save.ExecuteNonQuery() != 1) throw Missing();
        return chat with { Draft = draft };
    });

    internal SessionInfo RenamePrivate(ChatSelection selected, string title) => Write(tx =>
    {
        VerifySelection(tx, selected);
        Rename(tx, selected.Id, AvailableTitle(tx, title, selected.Id));
        return Require(tx, selected.Id);
    });
}
