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
    private long _lastEscape;

    private void Shortcuts(object? sender, KeyEventArgs e)
    {
        bool command = (e.KeyModifiers & (KeyModifiers.Meta | KeyModifiers.Control)) != 0;
        long previous = _lastEscape;
        _lastEscape = 0;
        if (e.Key == Key.Escape)
        {
            if (Chat.DismissCompletions()) { e.Handled = true; return; }
            if (Chat.ReturnToDraft()) { e.Handled = true; return; }
            if (Inspector.IsVisible) HideInspector();
            else if (Query.IsVisible) Search(null, e);
            else if (_current.Busy) Run(StopAsync);
            else if (_current is { Id: not null, IsGroup: false, HasComposer: true, RunsLocalModel: false, Submitting: false })
            {
                long now = Environment.TickCount64;
                if (previous != 0 && now - previous <= 550) Run(() => RewindAsync(_current, new(null, false)));
                else _lastEscape = now;
            }
            else return;
        }
        else if (e.Key == Key.N && (command || e.KeyModifiers == KeyModifiers.Alt)) Run(FreshAsync);
        else if (!command) return;
        else if (e.Key == Key.Z || e.Key == Key.T && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            if (RecoveryShortcut(e)) e.Handled = true;
            return;
        }
        else if (AdjustReading(e)) { e.Handled = true; return; }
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
            case Key.E: Run(() => ComposeAsync(_current)); break;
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
        ("Resume a chat", () => SessionCommandAsync(_current, "/resume", null)),
        ("Compose a prompt", () => ComposeAsync(_current)),
        ("Processing speed", () => FastAsync(_current)),
        ("Public web reader", () => BrowserAsync(_current)),
        ("Cycle tool progress", () => ChangeProgressAsync(_current, "")),
        (_toolProgress.Focus ? "Leave focus view" : "Enter focus view", () => ChangeProgressAsync(_current, "focus")),
        ("Model and reasoning for this chat", () => SessionModelAsync(_current)),
        (PrimaryPane.ShowTimestamps ? "Hide message times" : "Show message times", () => DisplayAsync(_current, true)),
        ("Quick reactions", () => QuickReactionsAsync(this)),
        (UsageButton.IsVisible ? "Hide usage and context" : "Show usage and context", () => DisplayAsync(_current, false)),
        ("Save transcript", () => SaveTranscriptAsync(_current)),
        ("Close current tab", CloseCurrentTabAsync),
        ("Reopen closed tab", ReopenClosedTabAsync),
        ("Undo a recent archive", PickArchiveAsync),
        (SplitOpen ? "Keep focused chat" : "Split chats", () => SplitAsync()),
        ("Chat personality", () => ChoosePersonalityAsync()),
        ("Find in chat", () => { Find(null, new()); return Task.CompletedTask; }),
        ("Rewind to a prompt", () => RewindAsync(_current, new(null, false))),
        ("Search conversations", () => { Search(null, new()); return Task.CompletedTask; }),
        ("Mark all private chats read", MarkAllPrivateReadAsync),
        ("Recall earlier chats", () => RecallAsync()),
        ("Filter chats by project", FilterProjectsAsync),
        ("Manage projects", ProjectsAsync),
        ("Choose a model", ChooseModelAsync),
        ("Mixture of Agents", () => MixtureAsync(_current)),
        (_ownedModel == null ? "Open a GGUF model" : "Return to local model", ManageLocalModelAsync),
        .. _current.Remote || _current.ApiManaged || _current.IsGroup ? Array.Empty<(string, Func<Task>)>() :
            new (string, Func<Task>)[] { (CodexAction, ManageCodexAsync) },
        ("Connect to Hermes", GatewayAsync),
        ("Group chats", GroupsAsync),
        ("Messaging bots", MessagingAsync),
        ("Messaging platform status", () => ProfileControlAsync(_current, "/platforms")),
        ("Inspect installed plugins", () => ProfileControlAsync(_current, "/plugins")),
        ("View Nous billing", () => ProfileControlAsync(_current, "/billing")),
        ("View Nous plan", () => ProfileControlAsync(_current, "/billing plan")),
        ("Local API and webhooks", LocalApiAsync),
        ("Pause or resume local work", ManageDispatchAsync),
        ("Switch agent", ProfilesAsync),
        ("Import an agent profile", ImportProfileAsync),
        ("Back up this agent", () => BackupAsync(false)),
        ("Restore a backup", () => BackupAsync(true)),
        ("Automatic chat deletion", () => RetentionAsync(_current)),
        ("Choose project", () => PickProjectAsync()),
        ("Attach files", AttachAsync),
        ("Paste image from clipboard", PasteImageAsync),
        ("Copy latest private response", () => ClipboardAsync(_current)),
        ("Record a voice note", RecordVoiceAsync),
        ("Transcribe a voice note", TranscribeAsync),
        ("Skills", SkillsAsync),
        ("Browse Skills Hub", () => SkillHubAsync()),
        ("Manage skill bundles", () => BrowseBundlesAsync(_current)),
        ("Skill curator", () => CuratorAsync(_current)),
        ("Star Map", JourneyAsync),
        ("Memory", MemoryAsync),
        ("Review memory proposals", () => OpenWriteInboxAsync("memory")),
        ("Review skill proposals", () => OpenWriteInboxAsync("skills")),
        ("Edit agent identity", () => IdentityAsync(this)),
        ("Learn from this chat", () => LearnAsync(null)),
        ("File checkpoints", () => CheckpointsAsync(false)),
        ("File history", () => FileHistoryAsync()),
        ("Retained file versions", () => FileRecoveryAsync(_current)),
        ("Git changes", () => ShowChangesAsync()),
        ("Git worktrees", () => WorktreeAsync(_current)),
        ("Chat activity", ShowActivityAsync),
        ("Live reply viewing", () => LiveControlAsync(_current)),
        ("Telegram handoff", () => TransferAsync(_current)),
        ("Background tasks and reviews", () => ShowBackgroundAsync()),
        ("Subagent activity", ShowWorkersAsync),
        ("Ask a side question", () => OpenSideQuestionAsync(_current)),
        ("Manage chat goal", () => ManageGoalAsync(_current)),
        ("Recurring checks", () => ManageLoopAsync(_current)),
        ("Undo latest file edit", () => CheckpointsAsync(true)),
        ("Routines", RoutinesAsync),
        ("Routine templates", () => TemplateControlAsync(_current, null)),
        ("Review automation suggestions", () => TemplateControlAsync(_current, null, true)),
        ("Routine inbox", InboxAsync),
        ("Task board", BoardAsync),
        ("Artifacts", ArtifactsAsync),
        ("Web sources", SourcesAsync),
        ("Generated images", () => GalleryAsync()),
        ("Current chat usage", () => SessionReportAsync()),
        ("Token usage", UsageAsync),
        ("Context breakdown", ContextWindowAsync),
        ("Activity insights", () => InsightsAsync()),
        ("Compress context", () => CompressAsync(null)),
        ("Branch chat", () => _current.Id == null ? FreshAsync() : BranchByIdAsync(_current.Id)),
        ("Settings", () => SettingsAsync()),
        ("Appearance", () => AppearanceAsync()),
        ("Reading settings", () => ReadingSettingsAsync()),
        ("Local diagnostics", ShowDiagnosticsAsync),
        ("About Hermes", ShowVersionAsync),
        ("Browse slash commands", () => BrowseGuideAsync(_current)),
        ("Keyboard shortcuts", () => BrowseGuideAsync(_current, DesktopGuide.Keyboard))
    ];

    private void Palette(object? sender, RoutedEventArgs e) => Run(() => CommandCenterAsync());

    private async Task CommandCenterAsync(string? search = null)
    {
        var chat = _current;
        if (LiveBlocksCommands(chat)) return;
        var host = _host;
        var codex = chat.Codex;
        IReadOnlyList<(string Title, Func<Task> Run)> commands = codex == null ? CommandsList() :
        [
            ("New chat", FreshAsync),
            ("End Codex chat", () => StopCodexAsync(codex)),
            ("Pause or resume local work", ManageDispatchAsync),
            ("Reading settings", () => ReadingSettingsAsync())
        ];
        var chosen = await PickAsync(this, "Command center", commands.Select(c => c.Title).ToArray(), search);
        if (chosen != null && !_closing && _current == chat && _host == host && chat.Codex == codex && !LiveBlocksCommands(chat))
            await commands.First(c => c.Title == chosen).Run();
    }

    internal void CommandMenu(Control target)
    {
        if (LiveBlocksCommands(_current)) return;
        if (_current.Codex is { } codex)
        {
            Ui.Menu(target, [("/codex", () => Run(() => StopCodexAsync(codex)))]);
            return;
        }
        var commands = new List<(string, Action)>();
        foreach (var name in new[] { "new", "model", "local", "goal", "projects", "skills", "memory", "learn", "undo", "status", "compress", "branch", "cron", "kanban", "help" })
        {
            if (_current.Remote && name is "learn" or "projects" or "local" or "model") continue;
            commands.Add(("/" + name, () => Run(() => SlashAsync(_current, "/" + name))));
        }
        if (!_current.Remote) commands.Add(("Pause or resume work…", () => Run(ManageDispatchAsync)));
        if (!_current.Remote && !_current.ApiManaged && !_current.RunsLocalModel)
            commands.Add(("/codex", () => Run(ManageCodexAsync)));
        if (_current.NeedsRecovery)
            commands.Add(("/discard", () => Run(() => ReviewDiscardAsync(_current, _current.Draft == "/" ? "/" : null))));
        if (!_current.Remote) commands.Add(("/autoprune", () => Run(() => RetentionAsync(_current, _current.Draft == "/" ? "/" : null))));
        if (!_current.Remote) commands.Add(("/moa", () => Run(() => MixtureAsync(_current, _current.Draft == "/" ? "/" : null))));
        if (!_current.Remote && _host.Settings.Allows(Toolset.Files))
            commands.Add(("/worktree", () => Run(() => WorktreeAsync(_current, _current.Draft == "/" ? "/" : null))));
        if (!_current.Remote && _host.Settings.Allows(Toolset.Skills))
        {
            commands.Add(("/bundles", () => Run(() => BrowseBundlesAsync(_current, _current.Draft == "/" ? "/" : null))));
            commands.Add(("/curator", () => Run(() => CuratorAsync(_current, _current.Draft == "/" ? "/" : null))));
            foreach (var bundle in KnownBundles(_host).Take(4))
                commands.Add(("/" + bundle.Slug + "   ·   bundle", () => InsertSkill(bundle.Slug)));
            var aliases = _bundleNames.GetOrCreateValue(_host);
            foreach (var skill in _host.Library.Skills.List().Take(8))
                if (!aliases.ContainsKey(skill.Name.Replace('_', '-'))) commands.Add(("/" + skill.Name, () => InsertSkill(skill.Name)));
        }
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
        if (IsSavedGoalControl(text))
        {
            chat.Warning = GoalContractHint;
            return true;
        }
        if (Matches(text.AsSpan().TrimStart(), "/codex"))
        {
            await CodexCommandAsync(chat, text);
            return true;
        }
        if (CommandHelp.IsHelp(text) || CommandHelp.Migration(text, GuideSurface(chat)) != null)
        {
            await GuideCommandAsync(chat, text, fromDraft: false);
            return true;
        }
        if (ModelControl(text))
        {
            await SessionModelAsync(chat, chat.Draft.Trim() == text ? chat.Draft : null);
            return true;
        }
        if (SessionCommand(text))
        {
            await SessionCommandAsync(chat, text, chat.Draft == "/" || chat.Draft.Trim() == text ? chat.Draft : null);
            return true;
        }
        string[] fields = text.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        string command = fields[0].ToLowerInvariant();
        string? value = fields.Length > 1 ? fields[1] : null;
        if (!chat.Remote && command == "/retry" && HoldNewWork(chat)) return true;
        if (command is "/status" or "/usage" && value != null)
            throw new ArgumentException("Use /status or /usage without arguments. Reports are read only.");
        if (chat.RunsLocalModel && command is not ("/context" or "/ctx") &&
            (value != null || command is not ("/new" or "/local" or "/help" or "/status" or "/usage")))
        {
            chat.Warning = "Use /help, /status, /usage, /context, /pause, /new or /local here. Start with // to send a literal slash.";
            return true;
        }
        if (chat.Draft.Trim() == text || chat.Draft == "/") chat.Draft = "";
        if (chat.Remote && command == "/retry")
        {
            if (value != null) throw new ArgumentException("Use /retry without arguments.");
            await RewindGatewayAsync(chat, new(-1, false), retry: true);
            return true;
        }
        if (command is "/undo" or "/rewind")
        {
            await RewindAsync(chat, RewindCommand.Parse(command, value));
            return true;
        }
        if (chat.Remote && command is "/controls" or "/goal" or "/subgoal" or "/loop" or "/heartbeat")
        {
            await RemoteAutomationAsync(chat, command, value, text);
            return true;
        }
        if (chat.Remote && command is not ("/new" or "/reset" or "/settings" or "/help" or "/learn" or "/checkpoints" or "/rollback" or "/sources" or "/context" or "/ctx" or "/inbox" or "/activity"))
        {
            await GatewayCommandAsync(text);
            return true;
        }
        switch (command)
        {
            case "/clear": await FreshAsync(); break;
            case "/local": await ManageLocalModelAsync(); break;
            case "/status": case "/usage": await SessionReportAsync(command == "/status"); break;
            case "/context": case "/ctx":
                bool expanded = value?.Trim().ToLowerInvariant() switch
                {
                    null or "" => false,
                    "all" or "--all" or "full" or "details" => true,
                    _ => throw new ArgumentException("Use /context [all] or /ctx [all].")
                };
                await ContextWindowAsync(expanded, readOnly: true);
                break;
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
            case "/skills": await SkillsAsync(); break;
            case "/hub": await SkillHubAsync(value); break;
            case "/memory": await MemoryAsync(); break;
            case "/soul": await IdentityAsync(this); break;
            case "/activity": case "/processes": await ShowActivityAsync(); break;
            case "/goal": case "/subgoal": await GoalCommandAsync(chat, command, value); break;
            case "/loop": await LoopCommandAsync(chat, value); break;
            case "/messaging": await MessagingAsync(); break;
            case "/api": case "/webhooks": await LocalApiAsync(); break;
            case "/learn": await LearnAsync(value); break;
            case "/checkpoints": await CheckpointsAsync(false); break;
            case "/file-history": await FileHistoryAsync(value); break;
            case "/rollback": await CheckpointsAsync(value != null, value); break;
            case "/cron": case "/routines": await RoutinesAsync(); break;
            case "/inbox": await InboxAsync(); break;
            case "/kanban": case "/board": await BoardAsync(); break;
            case "/compress": case "/compact": await CompressAsync(value); break;
            case "/retry":
                var store = _host.Store;
                var prompt = chat.Id == null ? null : await Task.Run(() => store.LatestUserMessage(chat.Id), _lifetime.Token);
                if (_current != chat || _host.Store != store || chat.Busy || chat.Removed) break;
                if (prompt == null) throw new InvalidOperationException("No message to retry.");
                if (IsSavedImageCommand(prompt.Content))
                {
                    chat.Warning = ImageCommand.Hint;
                    break;
                }
                if (IsSavedGoalControl(prompt.Content))
                {
                    chat.Warning = GoalContractHint;
                    break;
                }
                if (IsSavedToolControl(prompt.Content))
                {
                    chat.Warning = ToolControlCommand.Hint;
                    break;
                }
                if (IsSavedRecoveryCommand(prompt.Content))
                {
                    chat.Warning = FileRecoveryCommand.Hint;
                    break;
                }
                var last = new ChatItem(prompt);
                if (last.IsAutomaticPrompt) throw new InvalidOperationException("Review this goal or loop before resuming.");
                if (last.HasWorkspaceContext)
                {
                    await RetryWorkspaceInputAsync(chat, prompt);
                    break;
                }
                await RetryPromptAsync(chat, prompt);
                break;
            case "/export":
                if (chat.Id != null) await ExportAsync(chat.Id, value == "json");
                else throw new InvalidOperationException("There is no conversation to export yet.");
                break;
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
                    await SendComposerAsync(false);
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
        if (_current.RunsLocalModel) throw new InvalidOperationException("The local model accepts text only.");
        if (_current.IsGroup) throw new InvalidOperationException("Group chats currently support text messages only.");
        var files = await StorageProvider.OpenFilePickerAsync(new() { Title = "Attach documents, text or images", AllowMultiple = true });
        await AddAttachmentsAsync(files);
    }

    private async Task AddAttachmentsAsync(IEnumerable<IStorageFile> files)
    {
        RequireComposer();
        var chat = _current;
        if (chat.RunsLocalModel) throw new InvalidOperationException("The local model accepts text only.");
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
        if (_current.HasComposer && !_current.BrowsingInput && e.DataTransfer.Contains(DataFormat.File))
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
        if (_current.RunsLocalModel) throw new InvalidOperationException("Start a separate chat to work with a project.");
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
