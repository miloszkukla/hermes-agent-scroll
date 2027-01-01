using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Board;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private void Board(object? sender, RoutedEventArgs e) => Run(BoardAsync);

    internal async Task BoardAsync()
    {
        if (_gateway != null)
        {
            await GatewayCommandAsync("/kanban");
            return;
        }
        var board = _host.Board;
        var sheet = new Sheet("Task board", null, 1240, 805);
        var query = Ui.Input(null, "Search titles, descriptions and assignees");
        var archived = new CheckBox { Content = "Show archive" };
        var body = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var count = Ui.Label("", "signal");
        count.VerticalAlignment = VerticalAlignment.Center;
        var previous = Ui.Button("Previous", (_, _) => { }, "flat");
        var next = Ui.Button("Next", (_, _) => { }, "flat");
        const int pageSize = 100;
        int offset = 0;
        var display = new List<BoardTask>();
        string[] columns = ["Backlog", "Ready", "In progress", "Review", "Done"];

        void Render()
        {
            body.Children.Clear();
            var value = query.Text?.Trim() ?? "";
            var matches = display.Where(t =>
                $"{t.Title}\n{t.Body}\n{t.Assignee}\n{t.Id}".Contains(value, StringComparison.OrdinalIgnoreCase)).ToList();
            var names = archived.IsChecked == true ? new[] { "Archived" } : columns;
            foreach (var name in names)
            {
                var tasks = matches.Where(t => Lane(t.Status) == name).ToArray();
                var lane = new StackPanel { Spacing = 10, Width = 218 };
                var heading = Ui.Label($"{name}   {tasks.Length}", "section");
                heading.Margin = new(0, 6);
                lane.Children.Add(heading);
                foreach (var task in tasks)
                {
                    var item = new StackPanel { Spacing = 7 };
                    var status = Ui.Label(task.Status.ToUpperInvariant() + (task.Priority == 0 ? "" : $"   ·   P{task.Priority}"), "signal");
                    status.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(task.Status switch
                    {
                        "done" => "Success", "blocked" => "Danger", "running" => "AccentInk", _ => "Dim"
                    }));
                    item.Children.Add(status);
                    var title = Ui.Label(task.Title);
                    title.MaxLines = 4;
                    title.TextTrimming = TextTrimming.CharacterEllipsis;
                    title.FontWeight = FontWeight.SemiBold;
                    item.Children.Add(title);
                    if (task.Assignee != null) item.Children.Add(Ui.Label("@" + task.Assignee, "muted"));
                    var open = Ui.Button("", async (_, _) =>
                    {
                        try
                        {
                            await TaskDetailsAsync(sheet, task.Id);
                            Reload();
                        }
                        catch (Exception ex) { sheet.Fail(ex); }
                    }, "outline");
                    open.Content = item;
                    open.Padding = new Thickness(12);
                    open.HorizontalAlignment = HorizontalAlignment.Stretch;
                    open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    lane.Children.Add(open);
                }
                if (tasks.Length == 0) lane.Children.Add(Ui.Label("No tasks", "muted"));
                body.Children.Add(lane);
            }
            count.Text = display.Count == 0 ? "EMPTY" : $"{offset + 1}–{offset + display.Count}   /   {matches.Count} SHOWN";
            previous.IsEnabled = offset > 0;
            next.IsEnabled = display.Count == pageSize;
        }

        void Reload()
        {
            display = board.List(status: archived.IsChecked == true ? "archived" : null, limit: pageSize, offset: offset).ToList();
            if (display.Count == 0 && offset > 0)
            {
                offset -= pageSize;
                Reload();
                return;
            }
            Render();
        }

        void Page(int change)
        {
            try { offset = Math.Max(0, offset + change); Reload(); }
            catch (Exception ex) { sheet.Fail(ex); }
        }

        previous.Click += (_, _) => Page(-pageSize);
        next.Click += (_, _) => Page(pageSize);
        query.TextChanged += (_, _) => Render();
        archived.IsCheckedChanged += (_, _) => Page(-offset);
        var add = Ui.Button("New task", async (_, _) =>
        {
            try
            {
                if (await EditTaskAsync(sheet, null))
                {
                    archived.IsChecked = false;
                    query.Text = "";
                    Page(-offset);
                }
            }
            catch (Exception ex) { sheet.Fail(ex); }
        }, "primary");
        sheet.Form.Children.Add(Ui.Columns(query, Ui.Row(archived, add), "*,Auto"));
        sheet.Form.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = body, Height = Math.Clamp(Bounds.Height - 325, 210, 510)
        });
        sheet.Form.Children.Add(Ui.Columns(count, Ui.Row(previous, next), "*,Auto"));
        sheet.Actions.Children.Insert(0, Ui.Button("Refresh", (_, _) => Page(0)));
        Reload();
        await sheet.OpenAsync(this, query, _lifetime.Token);
    }

    private static string Lane(string status) => status switch
    {
        "triage" or "todo" => "Backlog", "ready" => "Ready", "blocked" or "running" => "In progress",
        "review" => "Review", "done" => "Done", _ => "Archived"
    };

    private Task<bool> EditTaskAsync(Window owner, BoardTask? task)
    {
        var sheet = new Sheet(task == null ? "New task" : "Edit task", task == null ? "Create" : "Save", 600, 580);
        var title = Ui.Input(task?.Title, "Task title");
        var body = Ui.Input(task?.Body, "Describe the goal and expected result", 6);
        var assigned = Ui.Input(task?.Assignee, "Optional assignee");
        var priority = new NumericUpDown { Minimum = -100, Maximum = 100, Value = task?.Priority ?? 0, Increment = 1 };
        var triage = new CheckBox { Content = "Send to triage", IsVisible = task == null };
        sheet.Form.Children.Add(Ui.Field("Title", title));
        sheet.Form.Children.Add(Ui.Field("Description", body));
        sheet.Form.Children.Add(Ui.Columns(Ui.Field("Assigned to", assigned), Ui.Field("Priority", priority)));
        sheet.Form.Children.Add(triage);
        sheet.Form.Children.Add(Ui.Label("Assignment records ownership. Starting a task updates its status without launching a model.", "muted"));
        sheet.Save = () =>
        {
            var board = _host.Board;
            var rank = (int)(priority.Value ?? 0);
            if (task == null)
                board.Create(title.Text ?? "", body.Text, assigned.Text, rank, triage: triage.IsChecked == true);
            else
            {
                board.Update(task.Id, title.Text ?? "", body.Text ?? "", rank);
                if (task.Assignee != assigned.Text) board.Assign(task.Id, assigned.Text);
            }
            return Task.CompletedTask;
        };
        return sheet.OpenAsync(owner, title, _lifetime.Token);
    }

    private async Task TaskDetailsAsync(Window owner, string id)
    {
        var board = _host.Board;
        var details = board.Details(id);
        var task = details.Task;
        var sheet = new Sheet("Task details", null, 710, 750);
        var form = sheet.Form.Children;
        form.Add(Ui.Label($"{task.Status.ToUpperInvariant()}   /   {task.Id}", "signal"));
        var title = Ui.Label(task.Title, "section");
        title.FontSize = 20;
        form.Add(title);
        if (!string.IsNullOrEmpty(task.Body)) form.Add(Ui.Label(task.Body));
        form.Add(Ui.Label($"{task.Assignee ?? "Unassigned"}  ·  Priority {task.Priority}  ·  {task.UpdatedAt.LocalDateTime:g}", "muted"));
        if (task.Result != null) form.Add(Ui.Label(task.Result));
        var transitions = new WrapPanel();
        var reason = Ui.Input(null, "Comment, result or reason", 3);
        void Action(string label, System.Action action, string? style = null, WrapPanel? parent = null)
        {
            var button = Ui.Button(label, (_, _) =>
            {
                try { action(); sheet.Close(true); }
                catch (Exception ex) { sheet.Fail(ex); }
            }, style);
            button.Margin = new(0, 0, 8, 8);
            (parent ?? transitions).Children.Add(button);
        }

        var edit = Ui.Button("Edit", async (_, _) =>
        {
            try { if (await EditTaskAsync(sheet, task)) sheet.Close(true); }
            catch (Exception ex) { sheet.Fail(ex); }
        });
        sheet.Actions.Children.Insert(0, edit);
        if (task.Status == "ready")
        {
            var project = new CheckBox
            {
                Content = "Allow read access to " + _current.Workspace,
                IsVisible = _current.Workspace != null && _host.Settings.Access != AccessMode.Chat && _host.Settings.Allows(Toolset.Files)
            };
            form.Add(project);
            var dispatch = Ui.Button("Run with agent", (_, _) => Run(async () =>
            {
                try
                {
                    if (await DispatchAsync(sheet, id, project.IsChecked == true ? _current.Workspace : null))
                        sheet.Close(true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { sheet.Fail(ex); }
            }), "outline");
            sheet.Actions.Children.Insert(0, dispatch);
        }
        if (task.Status == "ready") Action("Start", () => board.Transition(id, "running"), "primary");
        if (task.Status is "running" or "ready" or "review")
            Action("Complete", () => board.Transition(id, "done", reason.Text), "primary");
        if (task.Status is "ready" or "running")
            Action("Request review", () => board.RequestReview(id, reason.Text ?? ""));
        if (task.Status == "review") Action("Request changes", () => board.RequestChanges(id, reason.Text ?? ""));
        if (task.Status == "blocked") Action("Unblock", () => board.Unblock(id));
        if (task.Status is "ready" or "running" or "review") Action("Block", () => board.Block(id, reason.Text ?? ""));
        if (task.Status is "done" or "archived" or "triage" or "running")
            Action("Return to queue", () => board.Transition(id, "ready"));
        if (task.Status != "archived") Action("Archive", () => board.Transition(id, "archived"), "flat");
        form.Add(reason);
        Action("Comment", () => board.Comment(id, reason.Text ?? ""));
        form.Add(transitions);
        form.Add(Ui.Label("Dependencies", "section"));
        foreach (var parent in details.Parents)
        {
            var actions = new WrapPanel();
            Action("Remove", () => board.Unlink(parent.Id, id), "compact", actions);
            form.Add(Ui.Columns(Ui.Label($"{parent.Title}  ·  {parent.Status}"), actions, "*,Auto"));
        }
        if (task.Status != "running")
        {
            var candidates = board.List(limit: 200).Where(t => t.Id != id && !details.Parents.Any(p => p.Id == t.Id)).ToList();
            if (candidates.Count != 0)
            {
                var select = new ComboBox { ItemsSource = candidates.Select(t => t.Title).ToArray(), PlaceholderText = "Choose a prerequisite" };
                var actions = new WrapPanel();
                Action("Link", () =>
                {
                    if (select.SelectedIndex < 0) throw new ArgumentException("Choose a prerequisite.");
                    board.Link(candidates[select.SelectedIndex].Id, id);
                }, "outline", actions);
                form.Add(Ui.Columns(select, actions, "*,Auto"));
            }
        }
        foreach (var child in details.Children)
            form.Add(Ui.Label("Required by " + child.Title, "muted"));
        if (details.Comments.Count > 0) form.Add(Ui.Label("Comments", "section"));
        foreach (var comment in details.Comments)
            form.Add(Ui.Label($"{comment.Author}   ·   {comment.CreatedAt.LocalDateTime:g}\n{comment.Body}"));
        form.Add(Ui.Label("Activity", "section"));
        foreach (var item in details.Events.TakeLast(25).Reverse())
            form.Add(Ui.Label($"{item.CreatedAt.LocalDateTime:g}   {item.Kind.Replace('_', ' ')}   {item.Detail}", "muted"));
        await sheet.OpenAsync(owner, token: _lifetime.Token);
    }
}
