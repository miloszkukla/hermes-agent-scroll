using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private void Shortcuts(object? sender, KeyEventArgs e)
    {
        bool command = (e.KeyModifiers & (KeyModifiers.Meta | KeyModifiers.Control)) != 0;
        if (e.Key == Key.Escape)
        {
            if (Chat.DismissCompletions()) { e.Handled = true; return; }
            if (Inspector.IsVisible) HideInspector();
            else if (Query.IsVisible) Search(null, e);
            else if (_current.Busy) Run(StopAsync);
            else return;
        }
        else if (e.Key == Key.N && (command || e.KeyModifiers == KeyModifiers.Alt)) Run(FreshAsync);
        else if (!command) return;
        else switch (e.Key)
        {
            case Key.B: ToggleSidebar(null, e); break;
            case Key.Tab: Run(() => NextTabAsync(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1)); break;
            case Key.W: Run(CloseCurrentTabAsync); break;
            case Key.S when e.KeyModifiers.HasFlag(KeyModifiers.Shift): Run(() => SplitAsync()); break;
            case Key.G: Run(SteerAsync); break;
            case Key.T: Run(FreshAsync); break;
            case Key.F when e.KeyModifiers.HasFlag(KeyModifiers.Shift): Search(null, e); break;
            case Key.H when e.KeyModifiers.HasFlag(KeyModifiers.Shift): Run(() => RecallAsync()); break;
            case Key.F: Find(null, e); break;
            case Key.K: Palette(null, e); break;
            case Key.O: Run(() => PickProjectAsync()); break;
            case Key.V when e.KeyModifiers.HasFlag(KeyModifiers.Shift): Run(PasteImageAsync); break;
            case Key.OemComma: ShowSettings(null, e); break;
            case Key.L: Chat.Composer.Focus(); break;
            default: return;
        }
        e.Handled = true;
    }

    private IReadOnlyList<(string Title, Func<Task> Run)> CommandsList() =>
    [
        ("New chat", FreshAsync),
        ("Close current tab", CloseCurrentTabAsync),
        (SplitOpen ? "Keep focused chat" : "Split chats", () => SplitAsync()),
        ("Chat personality", () => ChoosePersonalityAsync()),
        ("Find in chat", () => { Find(null, new()); return Task.CompletedTask; }),
        ("Search conversations", () => { Search(null, new()); return Task.CompletedTask; }),
        ("Recall earlier chats", () => RecallAsync()),
        ("Filter chats by project", FilterProjectsAsync),
        ("Manage projects", ProjectsAsync),
        ("Choose a model", ChooseModelAsync),
        ("Connect to Hermes", GatewayAsync),
        ("Group chats", GroupsAsync),
        ("Messaging bots", MessagingAsync),
        ("Local API and webhooks", LocalApiAsync),
        ("Switch agent", ProfilesAsync),
        ("Import an agent profile", ImportProfileAsync),
        ("Back up this agent", () => BackupAsync(false)),
        ("Restore a backup", () => BackupAsync(true)),
        ("Choose project", () => PickProjectAsync()),
        ("Attach files", AttachAsync),
        ("Paste image from clipboard", PasteImageAsync),
        ("Record a voice note", RecordVoiceAsync),
        ("Transcribe a voice note", TranscribeAsync),
        ("Skills", SkillsAsync),
        ("Browse Skills Hub", () => SkillHubAsync()),
        ("Star Map", JourneyAsync),
        ("Memory", MemoryAsync),
        ("Edit agent identity", () => IdentityAsync(this)),
        ("Learn from this chat", () => LearnAsync(null)),
        ("File checkpoints", () => CheckpointsAsync(false)),
        ("File history", () => FileHistoryAsync()),
        ("Chat activity", ShowActivityAsync),
        ("Undo latest file edit", () => CheckpointsAsync(true)),
        ("Routines", RoutinesAsync),
        ("Routine inbox", InboxAsync),
        ("Task board", BoardAsync),
        ("Artifacts", ArtifactsAsync),
        ("Web sources", SourcesAsync),
        ("Generated images", () => GalleryAsync()),
        ("Token usage", UsageAsync),
        ("Context breakdown", ContextWindowAsync),
        ("Activity insights", () => InsightsAsync()),
        ("Compress context", () => CompressAsync(null)),
        ("Branch chat", () => _current.Id == null ? FreshAsync() : BranchByIdAsync(_current.Id)),
        ("Settings", () => SettingsAsync()),
        ("Appearance", () => AppearanceAsync()),
        ("Keyboard shortcuts", HelpAsync)
    ];

    private void Palette(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        var commands = CommandsList();
        var chosen = await PickAsync(this, "Command center", commands.Select(c => c.Title).ToArray());
        if (chosen != null) await commands.First(c => c.Title == chosen).Run();
    });

    internal void CommandMenu(Control target)
    {
        var commands = new List<(string, Action)>();
        foreach (var name in new[] { "new", "model", "projects", "skills", "memory", "learn", "undo", "status", "compress", "branch", "cron", "kanban", "help" })
        {
            if (_current.Remote && name is "learn" or "undo" or "projects") continue;
            commands.Add(("/" + name, () => Run(() => SlashAsync(_current, "/" + name))));
        }
        if (!_current.Remote && _host.Settings.Allows(Toolset.Skills))
            foreach (var skill in _host.Library.Skills.List().Take(8))
                commands.Add(("/" + skill.Name, () => InsertSkill(skill.Name)));
        Ui.Menu(target, commands);
    }

    private void InsertSkill(string name)
    {
        if (!_current.HasComposer) return;
        var draft = _current.Draft.Trim();
        _current.Draft = "/" + name + " " + (draft == "/" ? "" : draft);
        Chat.Composer.Focus();
        Chat.Composer.CaretIndex = _current.Draft.Length;
    }

    private async Task<bool> SlashAsync(ChatViewModel chat, string text)
    {
        string[] fields = text.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        string command = fields[0].ToLowerInvariant();
        string? value = fields.Length > 1 ? fields[1] : null;
        if (chat.Draft.Trim() == text || chat.Draft == "/") chat.Draft = "";
        if (chat.Remote && command is not ("/new" or "/reset" or "/settings" or "/help" or "/learn" or "/checkpoints" or "/undo" or "/sources" or "/context" or "/ctx"))
        {
            await GatewayCommandAsync(text);
            return true;
        }
        switch (command)
        {
            case "/new": case "/reset": case "/clear": await FreshAsync(); break;
            case "/help": await HelpAsync(); break;
            case "/status": case "/usage": await UsageAsync(); break;
            case "/context": case "/ctx": await ContextWindowAsync(); break;
            case "/insights": await InsightsAsync(value); break;
            case "/settings": await SettingsAsync(); break;
            case "/skin": case "/theme": await AppearanceAsync(value); break;
            case "/personality": await ChoosePersonalityAsync(value); break;
            case "/recall": await RecallAsync(value); break;
            case "/images": await GalleryAsync(); break;
            case "/sources": await SourcesAsync(); break;
            case "/projects": await ProjectsAsync(); break;
            case "/backup": await BackupAsync(false); break;
            case "/restore": await BackupAsync(true); break;
            case "/journey": case "/starmap": case "/memory-graph": await JourneyAsync(); break;
            case "/split": await SplitAsync(); break;
            case "/model":
                if (value == null) await ChooseModelAsync();
                else
                {
                    if (chat.Id is { } id) _host.Store.SetModel(id, value);
                    chat.Model = value;
                }
                break;
            case "/skills": await SkillsAsync(); break;
            case "/hub": await SkillHubAsync(value); break;
            case "/memory": await MemoryAsync(); break;
            case "/soul": await IdentityAsync(this); break;
            case "/activity": case "/processes": await ShowActivityAsync(); break;
            case "/messaging": await MessagingAsync(); break;
            case "/api": case "/webhooks": await LocalApiAsync(); break;
            case "/learn": await LearnAsync(value); break;
            case "/checkpoints": await CheckpointsAsync(false); break;
            case "/file-history": await FileHistoryAsync(value); break;
            case "/undo": await CheckpointsAsync(true); break;
            case "/cron": case "/routines": await RoutinesAsync(); break;
            case "/inbox": await InboxAsync(); break;
            case "/kanban": case "/board": await BoardAsync(); break;
            case "/compress": case "/compact": await CompressAsync(value); break;
            case "/branch": case "/fork":
                if (chat.Id != null) await BranchByIdAsync(chat.Id);
                break;
            case "/retry":
                var last = chat.Items.LastOrDefault(m => m.IsUser);
                if (last == null) throw new InvalidOperationException("No message to retry.");
                await BranchAsync(last.Source, true);
                await SendAsync();
                break;
            case "/title": case "/rename":
                if (chat.Id == null) throw new InvalidOperationException("Send a message before naming this chat.");
                if (value == null) await RenameAsync(chat.Id);
                else
                {
                    _host.Store.Rename(chat.Id, value);
                    chat.Title = value;
                    RefreshHeader();
                    await RefreshAsync();
                }
                break;
            case "/export":
                if (chat.Id != null) await ExportAsync(chat.Id, value == "json");
                else throw new InvalidOperationException("There is no conversation to export yet.");
                break;
            case "/tools":
            {
                var tools = await _host.DescribeToolsAsync(chat.Workspace, _lifetime.Token, canUseDesktop: true);
                await ShowTextAsync("Agent tools", tools.Count == 0 ? "Tools are disabled." :
                    "Interactive tools for this chat. MCP discovery requires separate approval.\n\n" +
                    string.Join("\n\n", tools.Select(t => t.Name + "\n" + t.Description)));
                break;
            }
            case "/stop": await StopAsync(); break;
            default:
                var name = command.TrimStart('/');
                if (_host.Settings.Allows(Toolset.Skills) && _host.Library.Skills.List().Any(s => s.Name == name))
                {
                    string guide;
                    chat.Submitting = true;
                    try { guide = await _host.Library.Skills.ReadForUseAsync(name, _lifetime.Token); }
                    finally { chat.Submitting = false; }
                    if (chat != _current || chat.Draft.Length > 0 || _closing) return true;
                    chat.Draft = $"Use the {name} skill.\n\n{guide}\n\n{value}";
                    await SendAsync();
                }
                else
                {
                    chat.Draft = text;
                    chat.Warning = $"Unknown command {command}. Enter /help for commands.";
                }
                break;
        }
        return true;
    }

    private async Task CompressAsync(string? focus)
    {
        if (_current.Remote)
        {
            await GatewayCommandAsync(("/compress " + focus).TrimEnd());
            return;
        }
        if (_current.Id is not { } id || _current.Busy)
            throw new InvalidOperationException("Choose a chat with completed messages first.");
        var request = CompressionRequest.Parse(focus);
        var chat = _current;
        chat.Busy = true;
        chat.Activity = "Compressing context…";
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        chat.Turn = cts;
        try
        {
            var result = await Task.Run(() => _host.CompressAsync(id, request.Focus, cts.Token,
                onUsage: usage => Avalonia.Threading.Dispatcher.UIThread.Post(() => chat.AddUsage(usage)),
                previewOnly: request.Preview, keepLast: request.KeepLast), cts.Token);
            if (chat != _current) return;
            if (request.Preview)
            {
                await ShowTextAsync("Compression preview", (result.Changed
                    ? $"Estimated change from {result.TokensBefore:N0} to {result.TokensAfter:N0} tokens using a local summary."
                    : "This history has too little eligible content to summarize.") +
                    "\n\nNo model was called. The conversation is unchanged. An actual model summary may have a different size.");
                return;
            }
            Status.Text = result.Changed ? $"Context compacted from {result.TokensBefore:N0} to {result.TokensAfter:N0} tokens"
                : "This conversation is too short to compact.";
        }
        finally { chat.Busy = false; chat.Turn = null; chat.Activity = ""; }
    }

    private void Usage(object? sender, RoutedEventArgs e) => Run(UsageAsync);

    private Task HelpAsync() => ShowTextAsync("Commands and shortcuts", """
        Alt+N or Ctrl+N    New chat
        Ctrl+Tab           Next chat tab
        Ctrl+Shift+Tab     Previous chat tab
        Ctrl+W             Close tab
        Ctrl+Shift+S       Split chats or keep focused chat
        Ctrl+G             Steer an active turn
        Ctrl+K             Command center
        Ctrl+B             Toggle conversation list
        Ctrl+Shift+F       Search history
        Ctrl+Shift+H       Recall earlier chats
        Ctrl+F             Find in this chat
        Ctrl+O             Choose project
        Ctrl+Shift+V       Attach clipboard image
        Ctrl+,             Preferences
        Ctrl+L             Focus composer
        Shift+Enter        New line
        Ctrl+Enter         Send
        Esc                Close panel or stop

        On macOS, use Command in place of Ctrl.

        /new  /model  /title  /status  /tools  /projects  /skin
        /skills  /hub [query]  /memory  /cron  /inbox  /kanban  /messaging  /settings
        /learn [focus]  /journey  /soul  /checkpoints  /file-history  /undo  /activity
        /context  /compress [--preview] [--keep N | focus]  /insights [days]  /usage  /api  /webhooks
        /branch  /retry  /split  /personality
        /recall [query]  /images  /sources  /export [json]  /backup  /restore  /help

        Start with a skill name, such as /code-review,
        followed by your task. Connected chats forward
        most commands to their Hermes gateway.
        """);

    private async Task ShowTextAsync(string title, string value)
    {
        var dialog = new Sheet(title, null, 670, 550);
        dialog.Form.Children.Add(new SelectableTextBlock
        {
            Text = value, FontFamily = Ui.Font("MonoFont"), TextWrapping = TextWrapping.Wrap, LineHeight = 22
        });
        dialog.Actions.Children.Insert(0, Ui.Button("Copy", async (s, _) => await Ui.CopyAsync((Button)s!, value)));
        await dialog.OpenAsync(this, token: _lifetime.Token);
    }

    internal async Task OpenExternalAsync(Uri uri)
    {
        if (MarkdownView.LinkTarget(uri.AbsoluteUri) == null) return;
        var sheet = new Sheet("Open in your browser?", "Open link", 560, 330);
        sheet.Form.Children.Add(Ui.Label(uri.IdnHost, "section"));
        sheet.Form.Children.Add(CodeText(uri.AbsoluteUri));
        sheet.Actions.Children.Insert(0, Ui.Button("Copy URL", (s, _) => Run(() => Ui.CopyAsync((Button)s!, uri.AbsoluteUri))));
        if (await sheet.OpenAsync(this, sheet.Cancel, _lifetime.Token) && !await Launcher.LaunchUriAsync(uri))
            throw new InvalidOperationException("The operating system could not open this link.");
    }

    internal async Task AttachAsync()
    {
        RequireComposer();
        if (_current.IsGroup) throw new InvalidOperationException("Group chats currently support text messages only.");
        var files = await StorageProvider.OpenFilePickerAsync(new() { Title = "Attach documents, text or images", AllowMultiple = true });
        await AddAttachmentsAsync(files);
    }

    private async Task AddAttachmentsAsync(IEnumerable<IStorageFile> files)
    {
        RequireComposer();
        var chat = _current;
        if (chat.IsGroup) throw new InvalidOperationException("Group chats currently support text messages only.");
        foreach (var file in files)
        {
            if (chat.Files.Count >= Attachments.Limit) throw new InvalidOperationException("Attach up to five files per turn.");
            await using var stream = await file.OpenReadAsync();
            var attachment = await Attachments.ReadAsync(file.Name, stream, _lifetime.Token);
            chat.Files.Add(attachment);
        }
        Chat.Composer.Focus();
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
        if (_current.HasComposer && e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void Dropped(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetFiles() is not { } files) return;
        if (OtherPane is { } other && new Rect(other.Bounds.Size).Contains(e.GetPosition(other))) ActivatePane(other);
        var local = files.OfType<IStorageFile>().ToArray();
        e.Handled = true;
        Run(() => AddAttachmentsAsync(local));
    }

    internal void ProjectMenu(Control target)
    {
        var menu = new List<(string, Action)>
        {
            ("Choose a project…", () => Run(() => PickProjectAsync())),
            ("Manage projects…", () => Run(ProjectsAsync))
        };
        if (_current.Workspace != null) menu.Add(("No project", () => Run(() => SetProjectAsync(null))));
        foreach (var path in _host.Store.Projects().Select(p => p.Workspace).Where(Directory.Exists).Take(8))
            menu.Add((path, () => Run(() => SetProjectAsync(path))));
        Ui.Menu(target, menu);
    }

    internal async Task<bool> PickProjectAsync()
    {
        if (_current.Remote) throw new InvalidOperationException("The gateway owns this workspace.");
        var folders = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Choose a project folder" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } path) return false;
        return await SetProjectAsync(path);
    }

    private async Task<bool> SetProjectAsync(string? path)
    {
        if (_current.Remote || _current.Busy) return false;
        if (_current.Workspace == path) return true;
        if (_current.Id != null)
        {
            _current.Warning = "Start a new chat to change projects. This keeps the original project instructions with this chat.";
            return false;
        }
        var chat = _current;
        if ((chat.Files.Count > 0 || !string.IsNullOrWhiteSpace(chat.Draft)) &&
            !await ConfirmAsync("Move this draft?", "Keep your draft and attachments in the new chat under " +
                (path ?? "no project") + "? Nothing will be sent.", "Move draft")) return false;
        if (chat != _current || chat.Id != null || chat.Busy) return false;
        if (path != null && !Directory.Exists(path)) throw new DirectoryNotFoundException("This folder is unavailable.");
        _current.Workspace = path;
        RefreshHeader();
        HideInspector();
        await SaveDraftAsync(chat);
        return true;
    }
}
