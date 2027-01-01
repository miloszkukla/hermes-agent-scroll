using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private int ProjectCommand()
    {
        var store = _host.Store;
        void Check(int count, params string[] options)
        {
            if (count >= 0 && _args.At(count) != null)
                throw new ArgumentException("Unexpected project arguments. Quote a name or folder containing spaces.");
            foreach (string key in _args.Keys)
                if (key is not ("home" or "profile" or "format" or "json" or "quiet" or "verbose") && !options.Contains(key))
                    throw new ArgumentException($"Unsupported project option --{key}.");
        }
        string Id() => _args.Require(2, "Supply the project ID or slug.");
        string PathArgument() => _args.Require(3, "Supply a folder path.");
        switch (_args.Action)
        {
            case "" or "list" or "ls":
                Check(2, "all", "archived");
                return ShowProjects(_args.Has("all"), _args.Has("archived"));
            case "create" or "new":
                Check(-1, "slug", "description", "primary", "use");
                return CreateProject();
            case "show":
                Check(3);
                return ShowProject(FindProject(Id()));
            case "edit" or "update":
                Check(3, "name", "description");
                if (!_args.Has("name") && !_args.Has("description"))
                    throw new ArgumentException("Supply --name or --description to update the project.");
                return ShowProject(store.UpdateProject(Id(), _args.Get("name"), _args.Get("description")));
            case "rename":
                Check(4);
                return ShowProject(store.UpdateProject(Id(), _args.Require(3, "Supply a new project name.")));
            case "add-folder":
                Check(4, "label", "primary");
                if (_args.Get("primary") is { Length: > 0 })
                    throw new ArgumentException("For add-folder, --primary is a flag.");
                return ShowProject(store.AddProjectFolder(Id(), Workspace(PathArgument()), _args.Get("label"), _args.Has("primary")));
            case "remove-folder":
                Check(4);
                return ShowProject(store.RemoveProjectFolder(Id(), AbsoluteFolder(PathArgument())));
            case "label":
                Check(4, "label");
                return ShowProject(store.UpdateProjectFolderLabel(Id(), AbsoluteFolder(PathArgument()), _args.Get("label")));
            case "set-primary":
                Check(4);
                return ShowProject(store.SetPrimaryFolder(Id(), Workspace(PathArgument())));
            case "archive" or "restore":
                Check(3);
                return ShowProject(store.ArchiveProject(Id(), _args.Action == "archive"));
            case "use":
                Check(3, "folder", "label");
                if (_args.At(2) == null)
                {
                    if (_args.Has("folder") || _args.Has("label"))
                        throw new ArgumentException("Supply a project ID or slug before selecting a folder.");
                    _host.Configure(_host.Settings with { Workspace = null });
                    return Print(new { cleared = true }, "Cleared the profile's default workspace.");
                }
                var project = FindProject(Id());
                string selected = ProjectWorkspace(project, _args.Get("folder"), _args.Get("label"));
                _host.Configure(_host.Settings with { Workspace = selected });
                return ShowProject(project);
            case "sessions":
                Check(-1, "query", "archived", "limit");
                if (_args.At(3) != null && _args.Has("query"))
                    throw new ArgumentException("Supply one search query.");
                string query = _args.Get("query") ?? _args.Join(3);
                var rows = store.BrowseProject(FindProject(Id()).Id, query, _args.Has("archived"), _args.Number("limit") ?? 50);
                return Print(rows, string.Join('\n', rows.Select(row =>
                    $"{(row.Pinned ? "*" : " ")} {row.Id}  {row.Updated.LocalDateTime:yyyy-MM-dd HH:mm}  {row.Title}")));
            default:
                throw new ArgumentException("Use project list, create, show, edit, rename, add-folder, remove-folder, label, set-primary, use, sessions, chat, archive or restore.");
        }
    }

    private int CreateProject()
    {
        string name = _args.Require(2, "Use project create NAME [DIR ...].");
        var paths = new List<string>();
        for (int i = 3; _args.At(i) is { } path; i++)
        {
            string folder = Path.TrimEndingDirectorySeparator(Workspace(path));
            if (!paths.Any(p => SamePath(p, folder))) paths.Add(folder);
        }
        string? primary = _args.Get("primary") is { } selected
            ? Path.TrimEndingDirectorySeparator(Workspace(selected)) : paths.FirstOrDefault();
        if (primary != null && !paths.Any(p => SamePath(p, primary)))
            paths.Insert(0, primary);
        if (_args.Has("use") && primary == null)
            throw new ArgumentException("Add a folder before using a project as the default.");

        var folders = paths.Select(path => new ProjectFolder(path, IsPrimary: primary != null && SamePath(path, primary)));
        var project = _host.Store.CreateProject(name, folders, _args.Get("description"), _args.Get("slug"));
        if (_args.Has("use"))
            _host.Configure(_host.Settings with { Workspace = project.PrimaryPath });
        return ShowProject(project);
    }

    private ProjectInfo FindProject(string identifier) =>
        _host.Store.GetProject(identifier) ?? throw new KeyNotFoundException("No matching project in this profile.");

    private static string AbsoluteFolder(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static string ProjectWorkspace(ProjectInfo project, string? path, string? label)
    {
        if (project.Archived)
            throw new ArgumentException("Restore this project before choosing a folder for a chat.");
        string? selected = project.PrimaryPath;
        if (path != null)
        {
            string absolute = AbsoluteFolder(path);
            selected = project.Folders.FirstOrDefault(folder => SamePath(folder.Path, absolute))?.Path
                ?? throw new ArgumentException("Choose one of this project's registered folders.");
        }
        else if (label != null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(label);
            var matches = project.Folders.Where(folder => label.Equals(folder.Label, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1)
                throw new ArgumentException("Choose a unique member label or select the path with --folder.");
            selected = matches[0].Path;
        }
        return Workspace(selected ?? throw new ArgumentException("Add a folder to this project before starting a chat."));
    }

    private string? DefaultMember(ProjectInfo project) =>
        _host.Settings.Workspace is { Length: > 0 } path && Path.IsPathFullyQualified(path)
            ? project.Folders.FirstOrDefault(f => SamePath(f.Path, AbsoluteFolder(path)))?.Path : null;

    private object ProjectSummary(ProjectInfo row) => new
    {
        row.Id, row.Slug, row.Name, row.Description, row.CreatedAt, row.Archived, row.PrimaryPath, row.Folders,
        defaultWorkspace = DefaultMember(row)
    };

    private int ShowProjects(bool all = false, bool archived = false)
    {
        var projects = _host.Store.ListProjects(all || archived).Where(row => !archived || row.Archived).ToArray();
        var rows = projects.Select(row =>
            $"{(DefaultMember(row) != null ? "*" : " ")} {row.Slug}  {row.Name}  [{row.Folders.Count} folders]{(row.Archived ? " (archived)" : "")}");
        return Print(projects.Select(ProjectSummary), projects.Length == 0 ? "No matching projects." : string.Join('\n', rows));
    }

    private int ShowProject(ProjectInfo project)
    {
        var lines = new List<string>
        {
            $"{project.Name}  [{project.Slug}]  {project.Id}{(project.Archived ? " (archived)" : "")}"
        };
        if (project.Description.Length != 0) lines.Add(project.Description);
        string? selected = DefaultMember(project);
        foreach (var member in project.Folders)
        {
            string label = member.Label == null ? "" : $"  ({member.Label})";
            string flags = (member.IsPrimary ? "  [primary]" : "") + (selected == member.Path ? "  [default]" : "");
            lines.Add("  " + member.Path + label + flags);
        }
        return Print(ProjectSummary(project), string.Join('\n', lines));
    }
}
