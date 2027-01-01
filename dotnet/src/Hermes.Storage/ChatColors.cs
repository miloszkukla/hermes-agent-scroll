using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

// Stable swatch indices follow the desktop palette in 30-degree hue steps.
public enum ChatColor
{
    Red = 0, Orange = 1, Yellow = 2, Lime = 3, Green = 4, Mint = 5,
    Cyan = 6, Azure = 7, Blue = 8, Violet = 9, Magenta = 10, Rose = 11
}

public sealed class ColorReview
{
    internal sealed record Stamp(string Id, long Created, bool Archived, ChatColor? Choice, long Revision,
        string? Workspace, string? Project, ChatColor? Inherited, long ProjectRevision);

    internal SessionStore Owner { get; }
    internal Stamp State { get; }
    public bool IsProject { get; }
    public DateTimeOffset CreatedAt => new(State.Created, TimeSpan.Zero);
    public bool Archived => State.Archived;
    public ChatColor? Choice => State.Choice;
    public ChatColor? Inherited => State.Inherited;
    public ChatColor? Effective => Choice ?? Inherited;

    internal ColorReview(SessionStore owner, bool project, Stamp state)
    {
        Owner = owner;
        IsProject = project;
        State = state;
    }
}

public sealed partial class SessionStore
{
    private static void ChatColorSchema(SqliteTransaction tx)
    {
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS session_colors (
                session_id TEXT PRIMARY KEY NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                swatch INTEGER CHECK(swatch BETWEEN 0 AND 11),
                revision INTEGER NOT NULL CHECK(revision>0)
            ) STRICT;
            CREATE TABLE IF NOT EXISTS project_colors (
                project_id TEXT PRIMARY KEY NOT NULL REFERENCES named_projects(id) ON DELETE CASCADE,
                swatch INTEGER CHECK(swatch BETWEEN 0 AND 11),
                revision INTEGER NOT NULL CHECK(revision>0)
            ) STRICT;
            """);
        schema.ExecuteNonQuery();
    }

    public IReadOnlyDictionary<string, ColorReview> ChatColors(IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var keys = JsonSerializer.Serialize(ids.Distinct(StringComparer.Ordinal));
        return Read(tx => ReadColors(tx, false, keys));
    }

    public IReadOnlyDictionary<string, ColorReview> ProjectColors() =>
        Read(tx => ReadColors(tx, true, null));

    private Dictionary<string, ColorReview> ReadColors(SqliteTransaction tx, bool project, string? keys)
    {
        // Resolve distinct workspaces once, including uncolored projects so
        // that the closest active project always wins, as in ProjectForPath.
        using var read = Command(tx, project ? """
            SELECT p.id,p.created,p.archived,c.swatch,coalesce(c.revision,0),NULL,NULL,NULL,0
            FROM named_projects p LEFT JOIN project_colors c ON c.project_id=p.id
            WHERE p.profile=$profile AND ($keys IS NULL OR p.id IN (SELECT value FROM json_each($keys)))
            """ : """
            WITH owners AS MATERIALIZED (
                SELECT s.id,s.created,s.archived,s.workspace FROM sessions s
                WHERE s.profile=$profile AND s.id IN (SELECT value FROM json_each($keys))
                    AND NOT EXISTS(SELECT 1 FROM api_managed a WHERE a.session_id=s.id)
            ), membership AS MATERIALIZED (
                SELECT w.workspace,(
                    SELECT p.id FROM project_folders f JOIN named_projects p ON p.id=f.project_id
                    WHERE p.profile=$profile AND p.archived=0 AND within_project(w.workspace,f.path)
                    ORDER BY length(f.path) DESC,p.created,p.id LIMIT 1
                ) AS project_id
                FROM (SELECT DISTINCT workspace FROM owners WHERE workspace IS NOT NULL AND instr(workspace,char(0))=0) w
            )
            SELECT s.id,s.created,s.archived,c.swatch,coalesce(c.revision,0),s.workspace,
                m.project_id,p.swatch,coalesce(p.revision,0)
            FROM owners s LEFT JOIN session_colors c ON c.session_id=s.id
            LEFT JOIN membership m ON m.workspace=s.workspace
            LEFT JOIN project_colors p ON p.project_id=m.project_id
            """, ("profile", Profile), ("keys", keys));
        using var rows = read.ExecuteReader();
        var results = new Dictionary<string, ColorReview>(StringComparer.Ordinal);
        while (rows.Read())
        {
            var state = new ColorReview.Stamp(rows.GetString(0), rows.GetInt64(1), rows.GetBoolean(2),
                rows.IsDBNull(3) ? null : (ChatColor)rows.GetInt32(3), rows.GetInt64(4), Text(rows, 5),
                Text(rows, 6), rows.IsDBNull(7) ? null : (ChatColor)rows.GetInt32(7), rows.GetInt64(8));
            results.Add(state.Id, new(this, project, state));
        }
        return results;
    }

    public void SetColor(ColorReview reviewed, ChatColor? choice)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        if (choice.HasValue && !Enum.IsDefined(choice.Value)) throw new ArgumentOutOfRangeException(nameof(choice));
        if (reviewed.Owner != this) throw new InvalidOperationException("Reopen the color picker in this profile.");
        Write(tx =>
        {
            var id = reviewed.State.Id;
            var current = ReadColors(tx, reviewed.IsProject, JsonSerializer.Serialize(new[] { id }));
            if (!current.TryGetValue(id, out var item) || item.State != reviewed.State)
                throw new InvalidOperationException("The chat, project or color changed. Reopen the color picker.");
            if (choice == reviewed.Choice) return;
            // A clear retains the revision so an old window cannot overwrite
            // an intervening change that was subsequently cleared.
            using var save = Command(tx, reviewed.IsProject ? """
                INSERT INTO project_colors(project_id,swatch,revision) VALUES($id,$swatch,1)
                ON CONFLICT(project_id) DO UPDATE SET swatch=excluded.swatch,revision=revision+1
                """ : """
                INSERT INTO session_colors(session_id,swatch,revision) VALUES($id,$swatch,1)
                ON CONFLICT(session_id) DO UPDATE SET swatch=excluded.swatch,revision=revision+1
                """, ("id", id), ("swatch", (int?)choice));
            save.ExecuteNonQuery();
        });
    }
}
