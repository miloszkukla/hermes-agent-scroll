using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Context;
using Hermes.Messaging;
using Hermes.Routines;
using Hermes.Tools;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private void Profiles(object? sender, RoutedEventArgs e) => Run(ProfilesAsync);
    private void Skills(object? sender, RoutedEventArgs e) => Run(SkillsAsync);
    private void Memory(object? sender, RoutedEventArgs e) => Run(MemoryAsync);
    private void Routines(object? sender, RoutedEventArgs e) => Run(RoutinesAsync);

    private async Task ProfilesAsync()
    {
        if (_gateway != null) { await GatewayAsync(); return; }
        var names = _host.Profile.Names().ToList();
        const string add = "+ Create agent";
        const string migrate = "Import an agent profile…";
        const string backup = "Back up this agent…";
        const string restore = "Restore a backup…";
        var choice = await PickAsync(this, "Agents", [.. names, add, migrate, backup, restore]);
        if (choice == null || choice == _host.Profile.Name) return;
        if (choice == backup || choice == restore)
        {
            await BackupAsync(choice == restore);
            return;
        }
        if (choice == migrate)
        {
            await ImportProfileAsync();
            return;
        }
        if (choice == add)
        {
            choice = await PromptAsync("Create agent", "Agent name");
            if (choice == null) return;
            if (names.Contains(choice, StringComparer.OrdinalIgnoreCase)) throw new ArgumentException("This agent already exists.");
        }
        await SwitchProfileAsync(choice);
    }

    internal async Task SwitchProfileAsync(string choice)
    {
        if (choice == _host.Profile.Name) return;
        RequireStoppedModel();
        RequireStoppedApi();
        RequireStoppedBackgroundTasks();
        if (_gateway != null) throw new InvalidOperationException("Return to this device before switching agents.");
        if (_messagingTask is { IsCompleted: false })
            throw new InvalidOperationException("Stop messaging bots before switching agents.");
        if (_open.Values.Any(c => c.Busy) || _host.Routines.List().Any(r => r.Running))
            throw new InvalidOperationException("Finish active chats and routines before switching agents.");
        if (_open.Values.Append(_current).Any(c => c.Files.Count > 0) || _fresh?.Files.Count > 0)
            throw new InvalidOperationException("Send or remove pending attachments before switching agents.");

        await SaveDraftAsync(_current);
        if (!await CanDiscardHistoryEditsAsync()) return;
        await DisposeApiAsync();
        var next = new AgentHost(new Profile(_host.Profile.Root, choice));
        _refreshTimer.Stop();
        _draftTimer.Stop();
        _queryTimer.Stop();
        await _lifetime.CancelAsync();
        if (_polling != null) await _polling;
        _lifetime.Dispose();
        _lifetime = new CancellationTokenSource();
        ResetViews();
        _host.Dispose();
        _host = next;
        _lowSpaceProfile = null;
        _botLog.Clear();
        _botModel = null;
        _ready = false;
        _showArchived = false;
        Query.Text = "";
        Query.IsVisible = false;
        App.SetAppearance(_host.Settings);
        await StartAsync();
    }

    private async Task SkillsAsync()
    {
        if (_gateway != null) { await GatewayCommandAsync("/skills"); return; }
        var catalog = _host.Library.Skills;
        var sheet = new Sheet("Skills", null, 780, 720);
        AddWriteInbox(sheet, "skills");
        if (!_current.ApiManaged && !_current.RunsLocalModel && !_current.IsGroup)
        {
            sheet.Form.Children.Add(Ui.Columns(Ui.Label("Load several guides with one shortcut.", "muted"),
                Ui.Button("Skill bundles", (_, _) => { sheet.Close(); Run(() => BrowseBundlesAsync(_current)); }, "outline"), "*,Auto"));
            sheet.Form.Children.Add(Ui.Columns(Ui.Label("Review inactive guides, pins and archives.", "muted"),
                Ui.Button("Curator", (_, _) => { sheet.Close(); Run(() => CuratorAsync(_current)); }, "outline"), "*,Auto"));
        }
        var search = Ui.Input(null, "Search skills by name, category or description");
        sheet.Form.Children.Add(search);
        var list = new StackPanel { Spacing = 12 };
        sheet.Form.Children.Add(list);
        var items = await Task.Run(() => catalog.List());
        void Filter()
        {
            list.Children.Clear();
            var matches = items.Where(s => $"{s.Name} {s.Description} {s.Category}".Contains(search.Text ?? "", StringComparison.OrdinalIgnoreCase));
            foreach (var group in matches.GroupBy(s => s.Category ?? "Personal"))
            {
                list.Children.Add(Ui.Label(group.Key.ToUpperInvariant(), "signal"));
                foreach (var skill in group)
                {
                    var item = new StackPanel { Spacing = 4 };
                    item.Children.Add(Ui.Label(skill.Name, "section"));
                    var description = Ui.Label(skill.Description, "muted");
                    description.MaxLines = 3;
                    description.TextTrimming = TextTrimming.CharacterEllipsis;
                    item.Children.Add(description);
                    var edit = Ui.Button("View", (_, _) =>
                    {
                        sheet.Close();
                        Run(() => SkillEditorAsync(skill));
                    });
                    var use = Ui.Button("Use", (_, _) => { sheet.Close(); InsertSkill(skill.Name); }, "outline");
                    var buttons = Ui.Row(edit, use);
                    buttons.VerticalAlignment = VerticalAlignment.Center;
                    list.Children.Add(Ui.Columns(item, buttons, "*,Auto"));
                }
            }
            if (list.Children.Count == 0) list.Children.Add(Ui.Label("No matching skills.", "muted"));
        }

        Filter();
        search.TextChanged += (_, _) => Filter();
        sheet.Actions.Children.Insert(0, Ui.Button("Skills Hub", (_, _) =>
        {
            sheet.Close();
            Run(() => SkillHubAsync());
        }, "outline"));
        sheet.Actions.Children.Insert(0, Ui.Button("Import skill", (_, _) =>
        {
            sheet.Close();
            Run(ImportSkillAsync);
        }, "outline"));
        sheet.Actions.Children.Insert(0, Ui.Button("Create skill", (_, _) =>
        {
            sheet.Close();
            Run(() => SkillEditorAsync(null));
        }, "primary"));
        await sheet.OpenAsync(this, search, _lifetime.Token);
    }

    private async Task SkillEditorAsync(SkillInfo? skill)
    {
        var catalog = _host.Library.Skills;
        var sheet = new Sheet(skill?.Name ?? "Create skill", skill?.IsBundled == true ? "Save personal copy" : "Save", 760, 710);
        var name = Ui.Input(skill?.Name, "skill-name");
        name.IsReadOnly = skill != null;
        var category = Ui.Input(skill?.Category, "Optional category");
        category.IsReadOnly = skill != null;
        var info = Ui.Input(null, "When should Hermes use this skill?");
        var source = Ui.Input(skill == null ? "" : catalog.Read(skill.Name), "Instructions in Markdown", 15);
        source.FontFamily = Ui.Font("MonoFont");
        source.FontSize = 13;
        sheet.Form.Children.Add(Ui.Columns(Ui.Field("Name", name), Ui.Field("Category", category)));
        if (skill == null) sheet.Form.Children.Add(Ui.Field("Description", info));
        sheet.Form.Children.Add(Ui.Field(skill == null ? "Instructions" : "SKILL.md", source));
        if (skill != null)
        {
            sheet.Actions.Children.Insert(0, Ui.Button("Export", (_, _) =>
            {
                sheet.Close();
                Run(() => ExportSkillAsync(skill.Name));
            }, "outline"));
            sheet.Actions.Children.Insert(0, Ui.Button("Use in chat", (_, _) => { sheet.Close(); InsertSkill(skill.Name); }));
            if (!skill.IsBundled)
                sheet.Actions.Children.Insert(0, Ui.Button("Delete", async (_, _) =>
                {
                    try
                    {
                        var confirm = new Sheet("Delete this skill?", "Delete", 460, 260);
                        confirm.Form.Children.Add(Ui.Label($"Remove the local skill “{skill.Name}”?"));
                        if (!await confirm.OpenAsync(sheet, confirm.Cancel)) return;
                        await catalog.DeleteAsync(skill.Name, _lifetime.Token);
                        sheet.Close();
                    }
                    catch (Exception ex) { sheet.Fail(ex); }
                }, "danger"));
        }
        sheet.Save = async () =>
        {
            var id = name.Text?.Trim() ?? "";
            var content = source.Text ?? "";
            if (skill == null) content = SkillCatalog.Template(id, info.Text ?? "", content);
            await catalog.SaveAsync(id, content, string.IsNullOrWhiteSpace(category.Text) ? null : category.Text.Trim(), _lifetime.Token);
            Status.Text = "Saved skill " + id;
        };
        await sheet.OpenAsync(this, skill == null ? name : source, _lifetime.Token);
    }

    internal async Task IdentityAsync(Window owner)
    {
        if (_gateway != null && owner == this)
            throw new InvalidOperationException("Return to this device to edit the local agent’s identity.");
        var profile = _host.Profile;
        var original = profile.ReadIdentity();
        var sheet = new Sheet("Agent identity", "Save identity", 740, 670);
        var editor = Ui.Input(original ?? SystemPromptBuilder.DefaultIdentity, "Agent identity", 14);
        editor.FontFamily = Ui.Font("MonoFont");
        var limit = SystemPromptBuilder.FileLimit(_host.Settings.ContextWindow);
        var count = Ui.Label("", "muted");
        void Size()
        {
            var length = editor.Text?.Length ?? 0;
            count.Text = $"{length:N0} characters  ·  {limit:N0} included before context limits";
            if (length > limit) count.Text += "  ·  Long instructions will be trimmed";
        }
        Size();
        editor.TextChanged += (_, _) => Size();
        sheet.Form.Children.Add(Ui.Label($"SOUL.md   //   {profile.Name}", "signal"));
        sheet.Form.Children.Add(Ui.Label("This sets the identity for new chats in this profile. Existing chats keep their original instructions. Never include API keys or private data.", "muted"));
        sheet.Form.Children.Add(editor);
        sheet.Form.Children.Add(count);
        sheet.Actions.Children.Insert(0, Ui.Button("Restore default", (_, _) => editor.Text = SystemPromptBuilder.DefaultIdentity, "outline"));
        sheet.Save = () =>
        {
            if (string.IsNullOrWhiteSpace(editor.Text)) throw new ArgumentException("Enter an identity or restore the default.");
            profile.SaveIdentity(editor.Text == SystemPromptBuilder.DefaultIdentity ? null : editor.Text, original);
            return Task.CompletedTask;
        };
        await sheet.OpenAsync(owner, editor, _lifetime.Token);
    }

    private async Task MemoryAsync()
    {
        if (_gateway != null) { await GatewayCommandAsync("/memory"); return; }
        var memory = _host.Library.Memory;
        var sheet = new Sheet("Memory", null, 680, 690);
        AddWriteInbox(sheet, "memory");
        sheet.Actions.Children.Insert(0, Ui.Button("Star Map", (_, _) =>
        {
            sheet.Close();
            Run(JourneyAsync);
        }, "outline"));
        sheet.Form.Children.Add(Ui.Label("Notes and preferences become part of the system prompt in future chats with this agent.", "muted"));
        var content = new StackPanel { Spacing = 16 };
        sheet.Form.Children.Add(content);
        void Refresh()
        {
            content.Children.Clear();
            foreach (var target in new[] { "memory", "user" })
            {
                var entries = memory.Read(target);
                var used = string.Join("\n§\n", entries).EnumerateRunes().Count();
                var limit = target == "memory" ? MemoryStore.MemoryLimit : MemoryStore.UserLimit;
                var heading = target == "memory" ? "Agent notes" : "About you";
                var add = Ui.Button("Add entry", (_, _) => Edit(target, null), "outline");
                content.Children.Add(Ui.Columns(Ui.Label($"{heading}  ·  {used} / {limit}", "section"), add, "*,Auto"));
                if (entries.Count == 0) content.Children.Add(Ui.Label("No entries yet.", "muted"));
                foreach (var entry in entries)
                    content.Children.Add(Ui.Columns(Ui.Label(entry), Ui.Button("Edit", (_, _) => Edit(target, entry)), "*,Auto"));
            }
        }

        async void Edit(string target, string? original)
        {
            try
            {
                var form = new Sheet(original == null ? "Add memory" : "Edit memory", "Save", 550, 380);
                var editor = Ui.Input(original, "Enter a note", 7);
                form.Form.Children.Add(editor);
                form.Save = () => memory.UpdateAsync(target, [new MemoryOperation(original == null ? "add" : "replace", editor.Text, original)]);
                if (original != null)
                    form.Actions.Children.Insert(0, Ui.Button("Remove", async (_, _) =>
                    {
                        try
                        {
                            await memory.UpdateAsync(target, [new MemoryOperation("remove", OldText: original)]);
                            form.Close(true);
                        }
                        catch (Exception ex) { form.Fail(ex); }
                    }, "danger"));
                if (await form.OpenAsync(sheet, editor)) Refresh();
            }
            catch (Exception ex) { sheet.Fail(ex); }
        }
        Refresh();
        await sheet.OpenAsync(this, token: _lifetime.Token);
    }

    private string ReportAddress(ReportTarget target)
    {
        var recipient = _host.ResolveReport(target);
        return $"{recipient.Alias}  ·  {recipient.Platform}  ·  {recipient.Address}";
    }

    private async Task ConfirmReportAsync(Sheet owner, ReportTarget target, string? workspace)
    {
        var review = new Sheet("Enable report delivery?", "Enable delivery", 530, 380);
        review.Form.Children.Add(Ui.Label(ReportAddress(target), "section"));
        review.Form.Children.Add(Ui.Label("Each run will automatically send the model’s reply to this recipient. Provider charges may apply."));
        if (workspace != null) review.Form.Children.Add(Ui.Label($"The reply may contain private files from {workspace}.", "signal"));
        if (!await review.OpenAsync(owner, review.Cancel, _lifetime.Token)) throw new OperationCanceledException();
        _host.ResolveReport(target);
    }

    private async Task RoutinesAsync()
    {
        if (_gateway != null) { await GatewayCommandAsync("/cron list"); return; }
        var sheet = new Sheet("Routines", null, 760, 640);
        sheet.Form.Children.Add(Ui.Label("Run prompts on a schedule while this agent is open or its CLI scheduler is running. Each run starts a new read-only chat.", "muted"));
        if (!_current.ApiManaged && !_current.RunsLocalModel && !_current.IsGroup)
        {
            void Open(bool suggestions)
            {
                sheet.Close();
                Run(() => TemplateControlAsync(_current, null, suggestions));
            }
            sheet.Form.Children.Add(Ui.Row(Ui.Button("Templates", (_, _) => Open(false), "outline"),
                Ui.Button("Suggestions", (_, _) => Open(true), "outline")));
        }
        var scheduler = _host.Routines;
        var list = new StackPanel { Spacing = 18 };
        sheet.Form.Children.Add(list);
        void Refresh()
        {
            list.Children.Clear();
            if (scheduler.LastTickError != null) list.Children.Add(Ui.Label(scheduler.LastTickError, "error"));
            foreach (var job in scheduler.List())
            {
                var description = new StackPanel { Spacing = 8 };
                description.Children.Add(Ui.Label(job.Name, "section"));
                description.Children.Add(Ui.Label(job.Prompt));
                var state = job.Running ? "Running" : job.Paused ? "Paused" : job.Completed ? "Completed" :
                    $"Next run {job.NextRunAt?.ToLocalTime():g}";
                description.Children.Add(Ui.Label($"{job.Schedule}  ·  {state}  ·  {Ui.Quantity(job.RunCount, "run")}", "muted"));
                if (job.Draft.Delivery is { } target)
                {
                    try { description.Children.Add(Ui.Label("Sends to " + ReportAddress(target), "signal")); }
                    catch (InvalidOperationException) { description.Children.Add(Ui.Label($"Review unavailable or changed recipient “{target.Alias}” before running.", "error")); }
                }
                if (job.LastError != null) description.Children.Add(Ui.Label(job.LastError, "error"));
                var buttons = new WrapPanel();
                void Action(string title, Func<Task> command, string? style = null)
                {
                    var button = Ui.Button(title, async (_, _) =>
                    {
                        try { await command(); if (sheet.IsVisible) Refresh(); }
                        catch (Exception ex) { sheet.Fail(ex); }
                    }, style);
                    button.Margin = new(0, 0, 8, 6);
                    buttons.Children.Add(button);
                }
                if (!job.Running)
                {
                    if (!job.Paused && !job.Completed) Action("Run now", async () =>
                    {
                        var review = new Sheet("Run this routine?", "Run now", 530, 490);
                        var extra = Ui.Input(null, "Context for this run", 4);
                        review.Form.Children.Add(Ui.Label(job.Name, "section"));
                        review.Form.Children.Add(Ui.Label(job.Prompt));
                        if (job.Draft.Delivery is { } recipient)
                            review.Form.Children.Add(Ui.Label("The reply will be sent to " + ReportAddress(recipient), "signal"));
                        review.Form.Children.Add(Ui.Field("Extra instructions (optional)", extra, "These apply to this run only."));
                        review.Form.Children.Add(Ui.Label("Uses your selected model. Provider charges may apply.", "muted"));
                        if (!await review.OpenAsync(sheet, review.Cancel, _lifetime.Token)) return;
                        sheet.Close();
                        Run(async () =>
                        {
                            Status.Text = $"Running {job.Name}…";
                            var note = string.IsNullOrWhiteSpace(extra.Text) ? null : extra.Text.Trim();
                            var result = await Task.Run(() => scheduler.RunNowAsync(job.Id, _lifetime.Token, note, job.Draft));
                            await RefreshAsync();
                            await ShowTextAsync(job.Name, result.Output ?? result.Error ?? result.Status.ToString());
                        });
                    }, "outline");
                    if (job.IsOneShot && job.Completed)
                        Action("Schedule again", async () =>
                        {
                            var form = new Sheet("Schedule again", "Schedule", 530, 350);
                            var schedule = Ui.Input(null, "in 30m");
                            form.Form.Children.Add(Ui.Label(job.Name, "section"));
                            form.Form.Children.Add(Ui.Field("New time", schedule, "Enter a delay or a future timestamp. This enables one new run."));
                            form.Save = async () =>
                            {
                                if (job.Draft.Delivery is { } recipient) await ConfirmReportAsync(form, recipient, job.Workspace);
                                scheduler.Rearm(job.Id, schedule.Text?.Trim() ?? "", job.Draft);
                            };
                            await form.OpenAsync(sheet, schedule, _lifetime.Token);
                        }, "outline");
                    if (!job.Completed)
                        Action(job.Paused ? "Resume" : "Pause", async () =>
                        {
                            if (job.Paused)
                            {
                                if (job.Draft.Delivery is { } recipient) await ConfirmReportAsync(sheet, recipient, job.Workspace);
                                scheduler.Resume(job.Id, job.Draft);
                            }
                            else scheduler.Pause(job.Id, job.Draft);
                        });
                    Action("Edit", () => { sheet.Close(); return EditRoutineAsync(job); });
                }
                else Action("Stop", () => { scheduler.Cancel(job.Id, job.Draft); return Task.CompletedTask; });
                Action("History", async () =>
                {
                    var entries = scheduler.History(job.Id);
                    var history = new Sheet("Run history", null, 640, 500);
                    if (entries.Count == 0) history.Form.Children.Add(Ui.Label("No runs recorded."));
                    foreach (var run in entries)
                    {
                        var skipped = run.MissedCount > 0 ? $"  ·  {run.MissedCount} missed" : "";
                        history.Form.Children.Add(Ui.Label($"{run.StartedAt.ToLocalTime():g}  ·  {run.Status}{skipped}", "section"));
                        history.Form.Children.Add(new SelectableTextBlock { Text = run.Output ?? run.Error ?? "", TextWrapping = TextWrapping.Wrap });
                    }
                    await history.OpenAsync(sheet);
                });
                if (!job.Running)
                    Action("Delete", async () =>
                    {
                        var confirm = new Sheet("Delete routine", "Delete", 460, 260);
                        confirm.Form.Children.Add(Ui.Label($"Delete “{job.Name}” and its run history?"));
                        if (await confirm.OpenAsync(sheet, confirm.Cancel)) scheduler.Delete(job.Id, job.Draft);
                    }, "danger");
                description.Children.Add(buttons);
                list.Children.Add(description);
                list.Children.Add(new Separator());
            }
            if (list.Children.Count == 0) list.Children.Add(Ui.Label("No routines scheduled. Create a reminder, a recurring project review or a daily briefing."));
        }
        Refresh();
        sheet.Actions.Children.Insert(0, Ui.Button("New routine", (_, _) => { sheet.Close(); Run(() => EditRoutineAsync(null)); }, "primary"));
        sheet.Actions.Children.Insert(1, Ui.Button("Refresh", (_, _) => Refresh()));
        sheet.Actions.Children.Insert(1, Ui.Button("Inbox", (_, _) => { sheet.Close(); Run(InboxAsync); }, "outline"));
        await sheet.OpenAsync(this, token: _lifetime.Token);
    }

    internal async Task EditRoutineAsync(Routine? job)
    {
        var form = new Sheet(job == null ? "New routine" : "Edit routine", "Save", 600, 700);
        var name = Ui.Input(job?.Name, "Morning briefing");
        var prompt = Ui.Input(job?.Prompt, "What should Hermes do each time?", 5);
        var schedule = Ui.Input(job?.Schedule, "every 2h");
        var zone = Ui.Input(job?.TimeZone, TimeZoneInfo.Local.Id);
        var repeat = new NumericUpDown { Minimum = 0, Maximum = 100000, Value = job?.Draft.Repeat ?? 0 };
        var catchUp = new ComboBox
        {
            ItemsSource = new[] { "Use agent setting", "Run once", "Skip missed runs" },
            SelectedIndex = job?.Draft.CatchUp switch { true => 1, false => 2, null => 0 }
        };
        var jitter = new NumericUpDown { Minimum = 0, Maximum = 3600, Value = job?.Draft.JitterSeconds ?? 0 };
        var grace = Ui.Input(job?.Draft.GraceMinutes?.ToString(), "Automatic");
        var paused = new CheckBox { Content = "Paused", IsChecked = job?.Paused == true };
        var workspace = job == null ? _current.Workspace : job.Workspace;
        var project = new CheckBox { Content = "Allow read access to " + workspace, IsChecked = job?.Workspace != null, IsVisible = !string.IsNullOrEmpty(workspace) };
        var next = Ui.Label("", "muted");
        void Preview()
        {
            try { next.Text = "Next occurrence  ·  " + RoutineSchedule.Next(schedule.Text ?? "", DateTimeOffset.UtcNow, Zone()).ToLocalTime().ToString("f"); }
            catch (Exception) { next.Text = "Enter a duration, timestamp or cron expression."; }
        }
        string? Zone() => string.IsNullOrWhiteSpace(zone.Text) ? null : zone.Text.Trim();
        schedule.TextChanged += (_, _) => Preview();
        zone.TextChanged += (_, _) => Preview();
        Preview();
        form.Form.Children.Add(Ui.Field("Name", name));
        form.Form.Children.Add(Ui.Field("Prompt", prompt));
        form.Form.Children.Add(Ui.Field("Schedule", schedule, "Examples include in 30m, every 2h and 0 9 * * 1-5."));
        form.Form.Children.Add(Ui.Columns(Ui.Field("Time zone", zone), Ui.Field("Run limit (0 for unlimited)", repeat)));
        form.Form.Children.Add(next);
        form.Form.Children.Add(project);
        IReadOnlyList<ReportDestination> destinations;
        try { destinations = _host.Reports.Destinations(_host.Profile.Name); }
        catch (InvalidOperationException ex) { destinations = []; form.Form.Children.Add(Ui.Label(Ui.Error(ex), "error")); }
        var previous = job?.Draft.Delivery;
        int selection = previous == null ? 0 : -1;
        var labels = new List<string> { "Local only" };
        foreach (var destination in destinations)
        {
            if (previous?.Alias == destination.Alias && previous.Fingerprint == destination.Fingerprint) selection = labels.Count;
            labels.Add($"{destination.Alias}  ·  {destination.Platform}  ·  {destination.Address}");
        }
        var delivery = new ComboBox { ItemsSource = labels, SelectedIndex = selection };
        if (labels.Count > 1 || previous != null)
            form.Form.Children.Add(Ui.Field("Deliver report", delivery, selection < 0
                ? $"The destination “{previous!.Alias}” changed or is unavailable. Choose a recipient or local only."
                : "External reports exclude private agent memory and identity. The reply is sent automatically."));
        form.Form.Children.Add(paused);
        form.Form.Children.Add(Ui.Field("Missed runs", catchUp, "Controls what happens when the agent restarts after a scheduled run was due."));
        form.Form.Children.Add(Ui.Label("Cron schedules only", "section"));
        form.Form.Children.Add(Ui.Columns(Ui.Field("Spread starts by up to (seconds)", jitter),
            Ui.Field("Grace period (minutes)", grace)));
        form.Form.Children.Add(Ui.Label("Scheduled turns use your configured model and can incur provider charges.", "muted"));
        form.Save = async () =>
        {
            int? minutes = null;
            if (!string.IsNullOrWhiteSpace(grace.Text))
                minutes = int.TryParse(grace.Text, out int value) ? value : throw new ArgumentException("Enter a grace period from 0 to 1440 minutes.");
            if (delivery.SelectedIndex < 0) throw new ArgumentException("Choose where to deliver this report.");
            ReportTarget? target = null;
            if (delivery.SelectedIndex > 0)
            {
                var destination = destinations[delivery.SelectedIndex - 1];
                target = new(destination.Alias, destination.Fingerprint);
                await ConfirmReportAsync(form, target, project.IsChecked == true ? workspace : null);
            }
            var draft = new RoutineDraft(name.Text ?? "", prompt.Text ?? "", schedule.Text ?? "", Zone(), paused.IsChecked == true,
                repeat.Value is > 0 ? (int)repeat.Value : null, catchUp.SelectedIndex switch { 1 => true, 2 => false, _ => null }, minutes,
                project.IsChecked == true ? workspace : null, jitter.Value is > 0 ? (int)jitter.Value : null, target);
            if (job == null) _host.Routines.Create(draft);
            else _host.Routines.Update(job.Id, draft, repeatSpecified: draft.Repeat != job.Draft.Repeat, expected: job.Draft);
            Status.Text = "Saved routine " + draft.Name;
        };
        await form.OpenAsync(this, name, _lifetime.Token);
    }
}
