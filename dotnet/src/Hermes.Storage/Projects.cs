using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed record ProjectFolder(string Path, string? Label = null, bool IsPrimary = false);

public sealed record ProjectInfo(string Id, string Slug, string Name, string Description, DateTimeOffset CreatedAt,
    bool Archived, IReadOnlyList<ProjectFolder> Folders)
{
    public string? PrimaryPath => Folders.FirstOrDefault(folder => folder.IsPrimary)?.Path;
}

public sealed partial class SessionStore
{
    // Projects are views over existing workspaces. There is deliberately no
    // dependency from a conversation, queue or draft to project metadata.
    private const string ProjectSchema = """
        CREATE TABLE IF NOT EXISTS named_projects (
            id TEXT PRIMARY KEY NOT NULL,
            profile TEXT NOT NULL,
            slug TEXT NOT NULL,
            name TEXT NOT NULL,
            description TEXT NOT NULL,
            created INTEGER NOT NULL,
            archived INTEGER NOT NULL DEFAULT 0,
            primary_key TEXT,
            UNIQUE(profile, slug),
            FOREIGN KEY(id, primary_key) REFERENCES project_folders(project_id, path_key)
                DEFERRABLE INITIALLY DEFERRED
        ) STRICT;
        CREATE UNIQUE INDEX IF NOT EXISTS active_primary ON named_projects(profile, primary_key)
            WHERE archived=0 AND primary_key IS NOT NULL;
        CREATE TABLE IF NOT EXISTS project_folders (
            sequence INTEGER PRIMARY KEY AUTOINCREMENT,
            project_id TEXT NOT NULL REFERENCES named_projects(id) ON DELETE CASCADE,
            path_key TEXT NOT NULL,
            path TEXT NOT NULL,
            label TEXT,
            UNIQUE(project_id, path_key)
        ) STRICT;
        """;

    public IReadOnlyList<ProjectInfo> ListProjects(bool includeArchived = false) =>
        Read(tx => ReadProjects(tx, null, includeArchived));

    public ProjectInfo? GetProject(string idOrSlug) =>
        Read(tx => ReadProjects(tx, ProjectSelector(idOrSlug), true).SingleOrDefault());

    private static string ProjectSelector(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return id.Trim().ToLowerInvariant();
    }

    private ProjectInfo RequireProject(SqliteTransaction tx, string id) =>
        ReadProjects(tx, ProjectSelector(id), true).SingleOrDefault() ??
            throw new KeyNotFoundException("The project is not available in this profile.");

    private IReadOnlyList<ProjectInfo> ReadProjects(SqliteTransaction tx, string? selector, bool includeArchived)
    {
        using var select = Command(tx, """
            SELECT p.id, p.slug, p.name, p.description, p.created, p.archived, f.path, f.label,
                   f.path_key=p.primary_key AS is_primary
            FROM named_projects p LEFT JOIN project_folders f ON f.project_id=p.id
            WHERE p.profile=$profile AND ($all OR p.archived=0)
                AND ($selector IS NULL OR p.id=$selector OR p.slug=$selector)
            ORDER BY p.created, p.id, is_primary DESC, f.sequence
            """, ("profile", Profile), ("all", includeArchived), ("selector", selector));
        using var rows = select.ExecuteReader();
        var result = new List<ProjectInfo>();
        var members = new List<ProjectFolder>();
        while (rows.Read())
        {
            string id = rows.GetString(0);
            if (result.Count == 0 || result[^1].Id != id)
            {
                members = [];
                result.Add(new(id, rows.GetString(1), rows.GetString(2), rows.GetString(3),
                    Utc(rows.GetInt64(4)), rows.GetBoolean(5), members.AsReadOnly()));
            }
            if (!rows.IsDBNull(6))
                members.Add(new(rows.GetString(6), Text(rows, 7), rows.GetBoolean(8)));
        }
        return result.AsReadOnly();
    }

    /// <summary>A nested folder belongs to the most specific matching project, with the oldest winning ties.</summary>
    public ProjectInfo? ProjectForPath(string path, bool includeArchived = false)
    {
        string? target = WorkspacePath(path);
        if (target == null) return null;
        return ListProjects(includeArchived)
            .SelectMany(project => project.Folders.Where(folder => ProjectContains(folder.Path, target))
                .Select(folder => (Project: project, Length: folder.Path.Length)))
            .OrderByDescending(item => item.Length).FirstOrDefault().Project;
    }

    public ProjectInfo CreateProject(string name, IEnumerable<ProjectFolder>? folders = null,
        string? description = null, string? slug = null)
    {
        name = ProjectName(name);
        string candidate = ProjectSlug(name, slug);
        var members = new Dictionary<string, ProjectFolder>(StringComparer.Ordinal);
        string? primary = null;
        foreach (var folder in folders ?? [])
        {
            string path = FolderPath(folder.Path);
            string key = PathKey(path);
            if (folder.IsPrimary)
            {
                if (primary != null && primary != key)
                    throw new ArgumentException("Choose only one primary folder.", nameof(folders));
                primary = key;
            }
            if (!members.ContainsKey(key) || folder.Label != null)
                members[key] = new(path, FolderLabel(folder.Label));
        }
        primary ??= members.Keys.FirstOrDefault();

        return Write(tx =>
        {
            string id = "p_" + Guid.NewGuid().ToString("N");
            using var insert = Command(tx, """
                INSERT INTO named_projects(id, profile, slug, name, description, created)
                VALUES($id, $profile, $slug, $name, $description, $created)
                """, ("id", id), ("profile", Profile), ("slug", UniqueSlug(tx, candidate)), ("name", name),
                ("description", ProjectDescription(description)), ("created", DateTimeOffset.UtcNow.UtcTicks));
            insert.ExecuteNonQuery();
            foreach (var folder in members.Values)
                WriteFolder(tx, id, folder.Path, folder.Label);
            SelectPrimary(tx, id, primary);
            return RequireProject(tx, id);
        });
    }

    public ProjectInfo UpdateProject(string id, string? name = null, string? description = null) =>
        ChangeProject(id, (tx, project) =>
        {
            using var update = Command(tx, """
                UPDATE named_projects SET name=$name, description=$description WHERE id=$id
                """, ("id", project.Id), ("name", name == null ? project.Name : ProjectName(name)),
                ("description", description == null ? project.Description : ProjectDescription(description)));
            update.ExecuteNonQuery();
        });

    public ProjectInfo ArchiveProject(string id, bool archived) => ChangeProject(id, (tx, project) =>
    {
        if (!archived && project.PrimaryPath is { } primary)
            CheckPrimary(tx, project.Id, PathKey(primary));
        using var update = Command(tx, "UPDATE named_projects SET archived=$archived WHERE id=$id",
            ("id", project.Id), ("archived", archived));
        update.ExecuteNonQuery();
    });

    public ProjectInfo AddProjectFolder(string id, string path, string? label = null, bool primary = false) =>
        ChangeProject(id, (tx, project) =>
        {
            string normalized = FolderPath(path);
            WriteFolder(tx, project.Id, normalized, label);
            if (primary || project.Folders.Count == 0)
                SelectPrimary(tx, project.Id, PathKey(normalized), project.Archived);
        });

    public ProjectInfo UpdateProjectFolderLabel(string id, string path, string? label) =>
        ChangeProject(id, (tx, project) =>
        {
            using var update = Command(tx, """
                UPDATE project_folders SET label=$label WHERE project_id=$id AND path_key=$key
                """, ("id", project.Id), ("key", PathKey(FolderPath(path))), ("label", FolderLabel(label)));
            if (update.ExecuteNonQuery() != 1) throw MissingFolder();
        });

    public ProjectInfo SetPrimaryFolder(string id, string path) => ChangeProject(id, (tx, project) =>
    {
        string key = PathKey(FolderPath(path));
        if (!project.Folders.Any(f => PathKey(f.Path) == key)) throw MissingFolder();
        SelectPrimary(tx, project.Id, key, project.Archived);
    });

    public ProjectInfo RemoveProjectFolder(string id, string path) => ChangeProject(id, (tx, project) =>
    {
        string key = PathKey(FolderPath(path));
        using var remove = Command(tx, "DELETE FROM project_folders WHERE project_id=$id AND path_key=$key",
            ("id", project.Id), ("key", key));
        if (remove.ExecuteNonQuery() != 1) throw MissingFolder();
        if (project.PrimaryPath != null && PathKey(project.PrimaryPath) == key)
        {
            var next = project.Folders.FirstOrDefault(folder => !folder.IsPrimary);
            SelectPrimary(tx, project.Id, next == null ? null : PathKey(next.Path), project.Archived);
        }
    });

    private ProjectInfo ChangeProject(string id, Action<SqliteTransaction, ProjectInfo> change) => Write(tx =>
    {
        var current = RequireProject(tx, id);
        change(tx, current);
        return RequireProject(tx, current.Id);
    });

    private static KeyNotFoundException MissingFolder() => new("This folder is not a member of the project.");

    private static void WriteFolder(SqliteTransaction tx, string id, string path, string? label)
    {
        using var save = Command(tx, """
            INSERT INTO project_folders(project_id, path_key, path, label) VALUES($id, $key, $path, $label)
            ON CONFLICT(project_id, path_key) DO UPDATE SET label=excluded.label WHERE $replace
            """, ("id", id), ("key", PathKey(path)), ("path", path), ("label", FolderLabel(label)), ("replace", label != null));
        save.ExecuteNonQuery();
    }

    private void SelectPrimary(SqliteTransaction tx, string id, string? key, bool archived = false)
    {
        if (key != null && !archived) CheckPrimary(tx, id, key);
        using var update = Command(tx, "UPDATE named_projects SET primary_key=$key WHERE id=$id",
            ("key", key), ("id", id));
        update.ExecuteNonQuery();
    }

    private void CheckPrimary(SqliteTransaction tx, string id, string key)
    {
        using var check = Command(tx, """
            SELECT slug FROM named_projects WHERE profile=$profile AND archived=0 AND primary_key=$key AND id<>$id
            """, ("id", id), ("key", key), ("profile", Profile));
        if (check.ExecuteScalar() is string owner)
            throw new InvalidOperationException($"Project '{owner}' already uses this primary folder. Select another folder.");
    }

    private string UniqueSlug(SqliteTransaction tx, string candidate)
    {
        using var check = Command(tx, "SELECT 1 FROM named_projects WHERE profile=$profile AND (slug=$slug OR id=$slug)",
            ("profile", Profile), ("slug", candidate));
        string slug = candidate;
        for (int n = 2; check.ExecuteScalar() != null; n++)
        {
            string suffix = FormattableString.Invariant($"-{n}");
            slug = candidate[..Math.Min(candidate.Length, 64 - suffix.Length)].TrimEnd('-', '_') + suffix;
            check.Parameters["$slug"].Value = slug;
        }
        return slug;
    }

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex SlugSeparators();

    private static string ProjectSlug(string name, string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            string slug = SlugSeparators().Replace(name.ToLowerInvariant(), "-").Trim('-');
            return slug.Length == 0 ? "project" : slug[..Math.Min(slug.Length, 64)].TrimEnd('-');
        }
        string custom = requested.Trim().ToLowerInvariant();
        if (custom.Length > 64 || !char.IsAsciiLetterOrDigit(custom[0]) ||
            !custom.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ArgumentException("Use a slug of 1–64 letters or digits, with optional internal hyphens or underscores.");
        return custom;
    }

    private static string ProjectName(string name) =>
        FolderLabel(name) ?? throw new ArgumentException("Choose a project name.", nameof(name));

    private static string? FolderLabel(string? value)
    {
        if (value == null) return null;
        string label = Whitespace().Replace(Invisible().Replace(value, ""), " ").Trim();
        if (label.EnumerateRunes().Count() > 100)
            throw new ArgumentException("Project names and folder labels are limited to 100 characters.");
        return label.Length == 0 ? null : label;
    }

    private static string ProjectDescription(string? value)
    {
        string description = Invisible().Replace(value ?? "", "").Trim();
        if (description.EnumerateRunes().Count() > 8192)
            throw new ArgumentException("Project descriptions are limited to 8,192 characters.");
        return description;
    }

    private static string FolderPath(string path) => WorkspacePath(path) ??
        throw new ArgumentException("Choose an absolute folder path.", nameof(path));

    private static string? WorkspacePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path))
            return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private static string PathKey(string path) => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;

    private static bool ProjectContains(string folder, string? path) =>
        path != null && path.StartsWith(folder, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
        (path.Length == folder.Length || Path.EndsInDirectorySeparator(folder) || path[folder.Length] == Path.DirectorySeparatorChar);
}
