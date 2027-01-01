using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Hermes.Desktop.ViewModels;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private void Projects(object? sender, RoutedEventArgs e) => Run(ProjectsAsync);

    internal async Task ProjectsAsync()
    {
        if (_gateway != null) throw new InvalidOperationException("Return to this device to manage local projects.");
        var host = _host;
        var store = host.Store;
        var sheet = new Sheet("Projects", null, 780, 720);
        var search = Ui.Input(null, "Search projects and folders");
        var archived = new CheckBox { Content = "Show archived" };
        var body = new StackPanel { Spacing = 18 };
        var defaultFolder = Ui.Label("", "muted");
        var clear = new Button { Content = "Clear default", Classes = { "flat" } };
        var all = Ui.Columns(search, archived, "*,Auto");
        var newProject = new Button { Content = "New project", Classes = { "primary" } };
        var back = new Button { Content = "All projects", Classes = { "flat" } };
        string? selected = null;
        string? browse = null;
        string? folder = null;
        IReadOnlyList<ProjectInfo> projects = [];
        IReadOnlyDictionary<string, ColorReview> colors = new Dictionary<string, ColorReview>();
        clear.Click += (_, _) => { try { ChangeDefault(null); } catch (Exception ex) { sheet.Fail(ex); } };
        newProject.Click += async (_, _) => { try { await EditInfoAsync(null); } catch (Exception ex) { sheet.Fail(ex); } };
        back.Click += (_, _) => RenderLibrary();
        sheet.Actions.Children.Insert(0, newProject);
        sheet.Actions.Children.Insert(0, back);
        sheet.Form.Children.Add(Ui.Label("Group related chats across folders. Each chat works in one folder at a time.", "muted"));
        sheet.Form.Children.Add(all);
        sheet.Form.Children.Add(Ui.Columns(defaultFolder, clear, "*,Auto"));
        sheet.Form.Children.Add(body);

        Button ActionButton(string label, Action action, string? style = "flat") =>
            ActionAsync(label, () => { action(); return Task.CompletedTask; }, style);

        Button ActionAsync(string label, Func<Task> action, string? style = "flat") =>
            Ui.Button(label, async (_, _) =>
            {
                sheet.Error.IsVisible = false;
                try { await action(); }
                catch (Exception ex) { sheet.Fail(ex); }
            }, style);

        void ChangeDefault(string? path)
        {
            if (path != null && !Directory.Exists(path)) throw new DirectoryNotFoundException("This folder is unavailable.");
            host.Configure(host.Settings with { Workspace = path });
            Refresh();
        }

        void Refresh()
        {
            projects = store.ListProjects(true);
            colors = store.ProjectColors();
            var path = host.Settings.Workspace;
            defaultFolder.Text = path == null ? "New chats start without a project." : "Default folder   ·   " + path;
            clear.IsVisible = path != null;
            if (selected != null && projects.FirstOrDefault(p => p.Id == selected) is { } project) RenderDetail(project);
            else RenderLibrary();
        }

        Control ProjectName(ProjectInfo project)
        {
            var name = Ui.Label(project.Name, "section");
            if (colors.GetValueOrDefault(project.Id)?.Choice is not { } color) return name;
            var tint = new ChatTint(color, true);
            ToolTip.SetTip(name, tint.Description);
            AutomationProperties.SetName(name, project.Name + " · " + tint.Description);
            return Ui.Columns(ColorMark(tint), name, "Auto,*");
        }

        void RenderLibrary()
        {
            selected = null;
            all.IsVisible = newProject.IsVisible = true;
            back.IsVisible = false;
            body.Children.Clear();
            bool Match(string? text) => text?.Contains(search.Text?.Trim() ?? "", StringComparison.OrdinalIgnoreCase) == true;
            foreach (var project in projects.Where(p => !p.Archived || archived.IsChecked == true)
                .OrderBy(p => p.Archived).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                if (!Match(project.Name) && !Match(project.Slug) && !Match(project.Description) &&
                    !project.Folders.Any(f => Match(f.Path) || Match(f.Label))) continue;
                int count = project.Folders.Count;
                var info = new StackPanel { Spacing = 5 };
                info.Children.Add(Ui.Label((project.Archived ? "ARCHIVED   ·   " : "") +
                    $"{count} {(count == 1 ? "FOLDER" : "FOLDERS")}   ·   {project.Slug}", "signal"));
                info.Children.Add(ProjectName(project));
                if (project.Description.Length != 0)
                    info.Children.Add(new TextBlock
                    {
                        Text = project.Description, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 2, Classes = { "muted" }
                    });
                var filter = ActionButton("Browse chats", () => { browse = project.Id; sheet.Close(true); }, "outline");
                filter.IsVisible = !project.Archived && count > 0;
                var buttons = Ui.Row(filter, ActionButton("Manage", () => RenderDetail(project)));
                buttons.VerticalAlignment = VerticalAlignment.Center;
                body.Children.Add(Ui.Columns(info, buttons, "*,Auto"));
            }
            if (body.Children.Count == 0)
                body.Children.Add(Ui.Label(projects.Count == 0 ? "Create a project to organize your folders." : "No matching projects.", "muted"));
        }

        void RenderDetail(ProjectInfo project)
        {
            selected = project.Id;
            back.IsVisible = true;
            all.IsVisible = newProject.IsVisible = false;
            body.Children.Clear();
            var info = new StackPanel { Spacing = 4 };
            info.Children.Add(Ui.Label((project.Archived ? "ARCHIVED   ·   " : "") + project.Slug, "signal"));
            info.Children.Add(ProjectName(project));
            if (project.Description.Length != 0) info.Children.Add(Ui.Label(project.Description, "muted"));
            var rename = ActionAsync("Rename", () => EditInfoAsync(project));
            var archive = ActionButton(project.Archived ? "Restore project" : "Archive project", () =>
            {
                store.ArchiveProject(project.Id, !project.Archived);
                selected = null;
                Refresh();
            }, "outline");
            body.Children.Add(Ui.Columns(info, Ui.Row(rename, archive), "*,Auto"));
            var heading = Ui.Label("Folders", "section");
            heading.VerticalAlignment = VerticalAlignment.Center;
            var color = ActionAsync("Project color", async () =>
            {
                if (!store.ProjectColors().TryGetValue(project.Id, out var review) ||
                    review.CreatedAt != project.CreatedAt || review.Archived != project.Archived)
                    throw new InvalidOperationException("The project changed. Reopen Projects.");
                if (await EditColorAsync(sheet, host, review, project.Name)) Refresh();
            });
            body.Children.Add(Ui.Columns(heading, Ui.Row(color, ActionAsync("Add folder", () => EditFolderAsync(project), "primary")), "*,Auto"));
            if (project.Folders.Count == 0) body.Children.Add(Ui.Label("Add a folder to start a chat here.", "muted"));
            foreach (var member in project.Folders)
            {
                var path = member.Path;
                bool exists = Directory.Exists(path);
                var infoRow = new StackPanel { Spacing = 5 };
                var marker = member.IsPrimary ? "PRIMARY" : "FOLDER";
                if (host.Settings.Workspace == path) marker += "   ·   DEFAULT";
                if (!exists) marker += "   ·   UNAVAILABLE";
                infoRow.Children.Add(Ui.Label(marker, "signal"));
                if (member.Label != null) infoRow.Children.Add(Ui.Label(member.Label, "section"));
                infoRow.Children.Add(Ui.Label(path, "muted"));
                var actions = new WrapPanel();
                if (exists && !project.Archived)
                {
                    actions.Children.Add(ActionButton("Chat here", () =>
                    {
                        if (store.GetProject(project.Id) is not { Archived: false } live ||
                            !live.Folders.Any(f => f.Path == path))
                            throw new InvalidOperationException("This project changed. Reopen it before starting a chat.");
                        folder = path;
                        sheet.Close(true);
                    }, "outline"));
                    if (host.Settings.Workspace != path)
                        actions.Children.Add(ActionButton("Use as default", () => ChangeDefault(path)));
                }
                if (!member.IsPrimary)
                    actions.Children.Add(ActionButton("Set primary", () => { store.SetPrimaryFolder(project.Id, path); Refresh(); }));
                actions.Children.Add(ActionAsync("Edit label", () => EditFolderAsync(project, member)));
                actions.Children.Add(ActionAsync("Remove", async () =>
                {
                    var confirm = new Sheet("Remove folder?", "Remove", 520, 325);
                    confirm.Form.Children.Add(Ui.Label(path, "section"));
                    confirm.Form.Children.Add(Ui.Label("This removes the folder from the project. Files, chats and your default folder stay where they are."));
                    if (await confirm.OpenAsync(sheet, confirm.Cancel))
                    {
                        store.RemoveProjectFolder(project.Id, path);
                        Refresh();
                    }
                }));
                infoRow.Children.Add(actions);
                body.Children.Add(infoRow);
            }
        }

        async Task EditInfoAsync(ProjectInfo? project)
        {
            var editor = new Sheet(project == null ? "New project" : "Rename project", project == null ? "Create" : "Save", 520, 445);
            var name = Ui.Input(project?.Name, "Project name");
            var description = Ui.Input(project?.Description, "What belongs here?", 4);
            name.MaxLength = 100;
            description.MaxLength = 8192;
            editor.Form.Children.Add(Ui.Field("Name", name));
            editor.Form.Children.Add(Ui.Field("Description", description, "Shown only in your project library."));
            editor.Save = () =>
            {
                if (project == null)
                {
                    store.CreateProject(name.Text ?? "", description: description.Text);
                    search.Text = "";
                }
                else store.UpdateProject(project.Id, name.Text ?? "", description.Text ?? "");
                return Task.CompletedTask;
            };
            if (await editor.OpenAsync(sheet, name)) Refresh();
        }

        async Task EditFolderAsync(ProjectInfo project, ProjectFolder? current = null)
        {
            var editor = new Sheet(current == null ? "Add folder" : "Edit label", current == null ? "Add" : "Save", 585, 395);
            var path = Ui.Input(current?.Path ?? _current.Workspace, "Absolute folder path");
            path.IsReadOnly = current != null;
            var label = Ui.Input(current?.Label, "Optional folder label");
            label.MaxLength = 100;
            var pick = Ui.Button("Browse…", async (_, _) =>
            {
                try
                {
                    var choices = await editor.StorageProvider.OpenFolderPickerAsync(new() { Title = "Add project folder" });
                    if (choices.FirstOrDefault()?.TryGetLocalPath() is { } chosen) path.Text = chosen;
                }
                catch (Exception ex) { editor.Fail(ex); }
            }, "outline");
            pick.IsVisible = current == null;
            editor.Form.Children.Add(Ui.Field("Folder", Ui.Columns(path, pick, "*,Auto")));
            editor.Form.Children.Add(Ui.Field("Label", label, "A shorter name for this folder in the project library."));
            editor.Save = () =>
            {
                if (current != null) store.UpdateProjectFolderLabel(project.Id, current.Path, label.Text);
                else
                {
                    if (path.Text is not { } target || !Path.IsPathFullyQualified(target) || !Directory.Exists(target))
                        throw new DirectoryNotFoundException("Choose an existing folder or enter its full path.");
                    store.AddProjectFolder(project.Id, target, label.Text);
                }
                return Task.CompletedTask;
            };
            if (await editor.OpenAsync(sheet, current == null ? path : label)) Refresh();
        }

        search.TextChanged += (_, _) => { if (selected == null) RenderLibrary(); };
        archived.IsCheckedChanged += (_, _) => { if (selected == null) RenderLibrary(); };
        Refresh();
        await sheet.OpenAsync(this, search, _lifetime.Token);
        if (_closing || _host != host || _gateway != null) return;
        if (folder != null)
        {
            await FreshAsync();
            await SetProjectAsync(folder);
            return;
        }
        if (browse != null)
        {
            _namedProjectId = browse;
            _projectFilter = null;
            _showArchived = false;
            _rowLimit = PageSize;
            Query.Text = "";
            Query.IsVisible = false;
            if (!Sidebar.IsVisible) ToggleSidebar(null, new());
        }
        await RefreshAsync();
    }
}
