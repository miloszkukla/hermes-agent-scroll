using System.Collections.Concurrent;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private void NewChat(object? sender, RoutedEventArgs e) => Run(FreshAsync);

    internal async Task FreshAsync()
    {
        ++_openRequest;
        await SaveDraftAsync(_current);
        _showArchived = false;
        _projectFilter = null;
        _namedProjectId = null;
        _rowLimit = PageSize;
        Query.Text = "";
        Query.IsVisible = false;
        _fresh ??= new ChatViewModel
        {
            Remote = _gateway != null, Model = _gateway == null ? _host.Settings.Model : null,
            Workspace = _gateway == null ? _host.Settings.Workspace : null,
            Draft = _gateway == null ? _host.Profile.ReadDraft() : ""
        };
        Select(_fresh);
        Remember(null);
        await RefreshAsync();
    }

    private void Remember(string? id)
    {
        if (_gateway == null && (_host.Settings.LastSession != id || _current.Archived && id != null))
            _host.RememberSession(id);
    }

    private void OpenRow(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ChatRow row }) Run(() => OpenAsync(row.Id));
    }

    internal async Task OpenAsync(string id, SessionChoice? choice = null)
    {
        var request = ++_openRequest;
        await SaveDraftAsync(_current);
        if (choice != null)
        {
            if (_gateway != null || id != choice.Id) throw new InvalidOperationException("Reopen the list in this profile.");
            _host.Sessions.Open(choice);
        }
        if (OtherPane?.DataContext is ChatViewModel next && next.Id == id)
        {
            Select(next);
            return;
        }
        if (_gateway is { } gateway)
        {
            var mounted = await MountChatAsync(gateway, id, () => request == _openRequest);
            if (mounted == null || request != _openRequest || gateway != _gateway) return;
            Select(mounted);
        }
        else
        {
            var host = _host;
            if (!_open.TryGetValue(id, out var chat) || !chat.Busy && !chat.Submitting && !chat.DraftConflict && !chat.HasReplyTarget)
            {
                var old = chat;
                var snapshot = await Task.Run(() => host.Store.HistoryPage(id, token: _lifetime.Token) ??
                    throw new KeyNotFoundException("The selected conversation is unavailable."));
                if (request != _openRequest || host != _host) return;
                if (choice != null) host.Sessions.Open(choice);
                var info = snapshot.Session;
                var local = _ownedModel?.SessionId == id ? _ownedModel : null;
                var codex = _ownedCodex?.SessionId == id ? _ownedCodex : null;
                chat = new ChatViewModel
                {
                    Id = id, Title = info.Title, Model = codex?.Model ?? info.Model ?? host.Settings.Model, Workspace = info.Workspace,
                    ApiManaged = info.ApiManaged, CanPost = !info.ApiManaged,
                    Goal = info.ApiManaged ? null : host.CurrentGoal(id),
                    Loop = info.ApiManaged ? null : host.CurrentLoop(id),
                    LocalModel = local,
                    Codex = codex,
                    NeedsProviderReview = local == null && codex == null && !info.ApiManaged && host.ReviewProvider(id).NeedsConfirmation,
                    Draft = info.Draft, Archived = info.Archived, InputTokens = info.InputTokens, OutputTokens = info.OutputTokens
                };
                if (old != null)
                    foreach (var file in old.Files) chat.Files.Add(file);
                chat.LoadWindow(snapshot);
                ShowOwnership(chat, host.ChatInUse(id));
                ReloadLocalQueue(chat);
                _open[id] = chat;
            }
            Select(chat);
            Remember(id);
        }
        // Keep in-flight conversations, pending quotes and attachments alive while inactive. Reopen
        // regular local histories from SQLite so CLI changes are visible after navigation.
        foreach (var pair in _open.ToArray())
            if (pair.Key != id && pair.Value != OtherPane?.DataContext && !pair.Value.Remote && !pair.Value.Busy && !pair.Value.Submitting &&
                !pair.Value.DraftConflict && !pair.Value.HasReplyTarget && pair.Value.Files.Count == 0)
            {
                pair.Value.Browser = null;
                _open.Remove(pair.Key);
            }
        await LoadRepliesAsync(_current);
        await RefreshAsync();
    }

    internal Task SendAsync() => _current.Codex is { } codex ? SendCodexTextAsync(_current, codex) : _current.Recalling is { } recall
        ? SendRecalledAsync(_current, recall) : SendComposerAsync();

    private async Task SendComposerAsync(bool expandReferences = true, string? payload = null, bool direct = true)
    {
        var chat = _current;
        if (chat.BrowsingInput) return;
        if ((payload != null || !direct || !expandReferences) && IsSavedGoalControl(payload ?? chat.Draft))
        {
            chat.Warning = GoalContractHint;
            return;
        }
        if (chat.Codex != null || (payload != null || !direct || !expandReferences) &&
            Matches((payload ?? chat.Draft).AsSpan().TrimStart(), "/codex"))
        {
            chat.Warning = CodexInputHint;
            return;
        }
        if (chat.ReplyTarget is { } reply)
        {
            await SendReplyAsync(chat, reply, payload == null && direct && expandReferences);
            return;
        }
        if ((payload != null || !direct || !expandReferences) && FileRecoveryCommand.Matches(payload ?? chat.Draft))
        {
            chat.Warning = FileRecoveryCommand.Hint;
            return;
        }
        if ((payload != null || !direct || !expandReferences) && ImageCommand.Matches(payload ?? chat.Draft))
        {
            chat.Warning = ImageCommand.Hint;
            return;
        }
        if ((payload != null || !direct || !expandReferences) && Matches((payload ?? chat.Draft).AsSpan().TrimStart(), "/browser"))
        {
            chat.Warning = BrowserHint;
            return;
        }
        if ((payload != null || !direct || !expandReferences) && ToolControlCommand.Matches(payload ?? chat.Draft))
        {
            chat.Warning = ToolControlCommand.Hint;
            return;
        }
        if (payload == null && !chat.Submitting && chat.HasComposer && IsOperatorCommand(chat.Draft))
        {
            await OperatorCommandAsync(chat);
            return;
        }
        if (chat.Busy || chat.Archived || chat.Submitting || !chat.CanPost) return;
        if (!CanStartBusyDraft(chat)) return;
        var text = payload ?? chat.Draft.Trim();
        if (text.Length == 0 && chat.Files.Count == 0) return;
        chat.Warning = null;
        LiveView? live = _live?.Chat == chat ? _live : null;
        var browser = chat.Browser;
        if (browser != null && (!direct || !expandReferences || payload != null || live != null || chat.Fast != null || chat.Reasoning != null ||
            chat.Files.Count != 0 || chat.DraftConflict || chat.WorkingElsewhere || chat.LocalQueue.Count != 0 ||
            text.StartsWith('/') && !ReaderControl(text) || WorkspaceReferences.HasReferences(text) || AttachedContext.IsExpanded(text)))
        {
            chat.Warning = ReaderOnly;
            return;
        }
        if (LiveReplyShare.ContainsInvitation(text) || live != null && (live.Share == null || text.StartsWith('/') ||
            payload != null || !expandReferences || chat.Files.Count != 0 || WorkspaceReferences.HasReferences(text)))
        {
            chat.Warning = LiveReplyShare.ContainsInvitation(text) ? LiveInputHint :
                "Only the owner can share a plain text reply. Disconnect live viewing for other messages.";
            return;
        }
        if (live?.Share is { } share && (!share.Connected || share.Closed))
        {
            RefreshLiveView();
            chat.Warning = "No viewer connected. Check the invitation or disconnect to send privately. Your draft is still here.";
            return;
        }
        if (payload == null && text.StartsWith('/') && IsBundleShortcut(text))
        {
            await InvokeBundleAsync(chat, chat.Draft);
            return;
        }
        if (chat.RoomId is { } roomId)
        {
            if (payload == null && CommandHelp.Retired(text))
            {
                await GuideCommandAsync(chat, text, fromDraft: true);
                return;
            }
            await SendGroupAsync(_rooms[roomId], text);
            return;
        }
        if (payload == null && text.StartsWith("//", StringComparison.Ordinal)) text = text[1..];
        else if (payload == null && text.StartsWith('/') && await SlashAsync(chat, text)) return;
        if (chat.Remote)
        {
            await SubmitRemoteAsync(chat, text);
            return;
        }
        if (HoldNewWork(chat)) return;
        if (chat.LocalQueue.Count != 0)
        {
            chat.Warning = "Review the held queue before sending another message. Your draft was kept.";
            return;
        }
        if (chat.RunsLocalModel)
        {
            if (chat.Files.Count != 0) throw new InvalidOperationException("Remove attachments before sending to a local text model.");
            await RunLocalTurnsAsync(chat, new ChatMessage("user", text), chat.Draft);
            return;
        }
        if (string.IsNullOrWhiteSpace(chat.Model))
        {
            await SetUpModelAsync();
            return;
        }
        var host = _host;
        if (chat.Id is { } existing && host.ReviewProvider(existing).NeedsConfirmation)
        {
            chat.NeedsProviderReview = true;
            await ChooseModelAsync();
            return;
        }
        host.ValidateModel(chat.Model);
        var files = chat.Files.ToArray();
        var originalDraft = chat.Draft;
        bool directText = direct && !chat.BusyDraft && expandReferences && payload == null && !originalDraft.TrimStart().StartsWith('/') &&
            files.Length == 0 && !WorkspaceReferences.HasReferences(text) && !AttachedContext.IsExpanded(text);
        var fast = directText ? chat.Fast : null;
        var reasoning = directText ? chat.Reasoning : null;
        ReviewedWorkspaceInput? review = null;
        if (expandReferences && WorkspaceReferences.HasReferences(text))
        {
            chat.Submitting = true;
            try
            {
                review = await ReviewInputAsync(chat, text, "Send snapshot");
                if (review == null) return;
                if (chat.Draft != originalDraft || !chat.Files.SequenceEqual(files) || chat.Busy || chat.LocalQueue.Count != 0)
                    throw new InvalidOperationException("The message changed. Review the selected files again.");
                text = review.Message;
            }
            finally { chat.Submitting = false; }
        }
        if (review != null && HoldNewWork(chat) || !PrepareLocalChat(chat, keepSpeed: fast != null, reader: browser, reasoning: reasoning)) return;
        if (live != null)
        {
            live.Sending = true;
            RefreshLiveView();
            if (_live != live) return;
        }
        try
        {
            await RunLocalTurnsAsync(chat, new ChatMessage("user", text, Attachments: files), originalDraft,
                workspaceInput: review, share: live?.Share, fast: fast, browser: browser, reasoning: reasoning);
        }
        finally { if (live != null && _live == live) EndLiveView(); }
    }

    private bool PrepareLocalChat(ChatViewModel chat, string? title = null, bool keepSpeed = false, BrowserConnection? reader = null, ReasoningSelection? reasoning = null,
        bool preserveCommandDraft = false)
    {
        if (reader != chat.Browser) throw new InvalidOperationException(ReaderOnly);
        var host = _host;
        var originalDraft = chat.Draft;
        if (chat.Id == null)
        {
            var row = host.CreateInteractiveChat(title, chat.Workspace, chat.Model, reasoning);
            if (!keepSpeed) chat.Fast = null;
            if (reasoning == null) chat.Reasoning = null;
            chat.Id = row.Id;
            chat.Title = row.Title;
            if (_personalities.Remove("", out var personality)) _personalities[row.Id] = personality;
            _open[row.Id] = chat;
            AdoptDraftTab(chat);
            _fresh = null;
            if (SideDraft(originalDraft)) originalDraft = preserveCommandDraft ? chat.SavedText ?? "" : "";
            if (!host.Store.TrySaveDraft(row.Id, "", originalDraft))
                throw new InvalidOperationException(DraftChangedElsewhere);
            FreshDraft.Retire(host.Profile, chat.SavedText);
            chat.SavedText = originalDraft;
            Remember(row.Id);
        }
        else if (!TrySaveEditor(chat)) return false;
        return true;
    }

    private async Task<bool> SendLocalTurnAsync(ChatViewModel chat, ChatMessage? input, string? originalDraft,
        QueueClaim? queued, Preferences? settings, CancellationToken token, SessionGoal? goal = null, int? additionalTurns = null,
        SessionLoop? loop = null, ReviewedWorkspaceInput? workspaceInput = null, LiveReplyShare? share = null,
        FastSelection? fast = null, BrowserConnection? browser = null, ReasoningSelection? reasoning = null,
        RecalledInput? recall = null, ReplySelection? reply = null, ICodexChat? codex = null)
    {
        if (chat.Codex != codex) throw new InvalidOperationException(CodexInputHint);
        var host = _host;
        var id = chat.Id!;
        var local = chat.LocalModel;
        using var steering = codex == null && local == null && goal == null && loop == null && browser == null && recall == null && reply == null ? new TurnSteering() : null;
        chat.Steering = steering;
        var busy = steering != null && share == null && BusyMode(chat) is not BusyInputMode.Default and var mode
            ? new BusyInputTurn(steering, mode) : null;
        chat.BusyInput = busy;
        using var physical = CancellationTokenSource.CreateLinkedTokenSource(token);
        var owner = new RequestOwner(host, chat, id, chat.Turn, physical.Token, ForegroundOnly: browser != null);
        var goalReview = goal?.Contract != null ? GoalRunReview(owner) : null;
        Task<T> Prompt<T>(Func<Task<T>> prompt) => busy == null ? prompt() : busy.PromptAsync(prompt);
        chat.Activity = loop != null ? "Review loop…" : goal == null ? "Thinking…" : "Review goal…";
        chat.ShowLatest();
        chat.Following = true;
        chat.SetProgress(_toolProgress);
        chat.FocusSummary();
        int hidden = 0;
        string? previousTool = null;
        var pending = new ConcurrentQueue<object>();
        bool accepted = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };

        void Flush()
        {
            if (pending.IsEmpty) return;
            var textBuffer = new StringBuilder();
            while (pending.TryDequeue(out var item))
            {
                if (item is string delta)
                {
                    textBuffer.Append(delta);
                    continue;
                }
                if (item is TokenUsage tokens)
                {
                    chat.AddUsage(tokens);
                    continue;
                }
                if (item is GoalProgress step)
                {
                    chat.Goal = step.Goal;
                    chat.Activity = step.Phase switch
                    {
                        GoalPhase.Checking => "Checking goal…",
                        GoalPhase.Acting => $"Goal turn {step.Goal.TurnsUsed} of {step.Goal.MaxTurns}",
                        _ => ""
                    };
                    continue;
                }
                if (item is LoopProgress tick)
                {
                    chat.Loop = tick.Loop;
                    chat.Activity = tick.Phase switch
                    {
                        LoopPhase.Waiting => $"Next check at {tick.Loop.NextDueAt?.LocalDateTime:HH:mm:ss}",
                        LoopPhase.Checking => "Evaluating stop condition…",
                        LoopPhase.Acting => $"Check {tick.Loop.TicksUsed} of {tick.Loop.MaxTicks}",
                        _ => ""
                    };
                    continue;
                }
                var message = (ChatMessage)item;
                if (message.Role == "tool" && chat.Progress.Focus)
                {
                    if (chat.Progress.WouldShow(message.ToolName, previousTool)) hidden++;
                    previousTool = message.ToolName;
                }
                var attaching = reply != null && message.Role == "user" && !accepted;
                if (message.Role == "user" && !accepted)
                {
                    accepted = true;
                    if (reply != null && chat.ReplyTarget == reply) chat.ReplyTarget = null;
                    chat.ClearInputHistory(submitted: true);
                    chat.CanSteer = steering != null;
                    if (queued != null && chat.QueuePermit is { } permit && permit.Ids.FirstOrDefault() == queued.InputId)
                        permit.Ids.RemoveAt(0);
                    if (originalDraft != null)
                    {
                        if (chat.Draft == originalDraft) chat.Draft = "";
                        foreach (var file in input?.Attachments ?? []) chat.Files.Remove(file);
                        if (!SideDraft(chat.Draft) && !TrySaveEditor(chat) && chat.Draft.Length == 0)
                        {
                            // Another client wrote a new draft after we submitted this message.
                            // Keep it on disk without repopulating a just-cleared composer.
                            chat.SavedText = "";
                            chat.Warning = "Sent. Another window saved a different draft. Reopen this chat to load it.";
                            chat.DraftConflict = false;
                        }
                    }
                    ReloadLocalQueue(chat);
                    chat.Title = host.Store.Get(id)?.Title ?? chat.Title;
                    if (_current == chat) RefreshHeader();
                    else if (_tabs.Contains(TabId.Of(chat))) RecordTab(chat);
                    Run(RefreshAsync);
                }
                // A committed assistant message contains every delta received so far.
                textBuffer.Clear();
                chat.Commit(message);
                if (attaching && reply != null && message.Sequence > 0 &&
                    chat.Items.LastOrDefault() is { } current && current.Source == message)
                    current.ShowReply(new ReplyQuote(reply.SourceSequence, reply.Author, reply.Excerpt));
            }
            if (textBuffer.Length != 0) chat.Stream(textBuffer.ToString());
            ViewFor(chat)?.Follow();
        }

        timer.Tick += (_, _) =>
        {
            try { Flush(); }
            catch (Exception ex)
            {
                chat.Warning = Ui.Error(ex);
                chat.QueuePermit = null;
                chat.Turn?.Cancel();
            }
        };
        timer.Start();
        try
        {
            if (codex != null)
            {
                if (_ownedCodex != codex || codex.SessionId != id || input == null || originalDraft == null)
                    throw new InvalidOperationException(CodexInputHint);
                var textOnly = new TurnCallbacks(pending.Enqueue, pending.Enqueue, Usage: pending.Enqueue);
                await Task.Run(() => codex.SendAsync(input.Content, textOnly, token), token);
                return false;
            }
            var callbacks = new TurnCallbacks(pending.Enqueue, pending.Enqueue,
                (request, token) => Prompt(() => request.ToolName switch
                {
                    "goal_contract_run" => goalReview?.Invoke(request, token) ?? Task.FromResult(false),
                    "goal_run" when goalReview != null => Task.FromResult(false),
                    _ => ApproveAsync(chat, request, token, owner)
                }),
                (question, token) => Prompt(() => AskAsync(chat, question, token, owner)), pending.Enqueue,
                message => Dispatcher.UIThread.Post(() => chat.Warning = message), steering, Personality: PersonalityFor(chat))
            {
                WorkspaceInput = workspaceInput,
                RecalledInput = recall,
                Reply = reply,
                LiveReply = share,
                Fast = fast,
                Browser = browser, Reasoning = reasoning,
                ReviewSnapshot = browser == null ? null : (request, ct) => Prompt(() => ReviewBrowserAsync(chat, host, browser, request, ct)),
                OfferFallbacks = reply == null && browser == null && reasoning == null && workspaceInput == null && (input == null || !AttachedContext.IsExpanded(input.Content)),
                Desktop = (request, ct) => Prompt(() => OnDispatcherAsync(() => ApplyDesktopRequestAsync(chat, request, ct), ct))
            };
            if (local != null)
            {
                if (goal != null || loop != null || queued != null || input == null || workspaceInput != null)
                    throw new InvalidOperationException("The local model accepts direct text messages only.");
                await Task.Run(() => local.SendAsync(input.Content, callbacks, token), token);
                return false;
            }
            if (goal != null)
            {
                var result = await Task.Run(() => host.RunGoalAsync(id, goal.Revision, callbacks, token,
                    pending.Enqueue, additionalTurns), token);
                if (result == null) chat.Warning = "Goal paused. No turn started.";
                return false;
            }
            if (loop != null)
            {
                var result = await Task.Run(() => host.RunLoopAsync(id, loop.Revision, callbacks, token, pending.Enqueue), token);
                if (result == null) chat.Warning = "Loop paused. No check started.";
                return false;
            }
            ArgumentNullException.ThrowIfNull(input);
            var answer = await Task.Run(() => host.SendAsync(id, input.Content, callbacks, input.Attachments, token,
                expectedSettings: settings, queued: queued), token);
            return !answer.IsError && !token.IsCancellationRequested;
        }
        finally
        {
            physical.Cancel();
            timer.Stop();
            chat.Steering = null;
            try { Flush(); }
            finally
            {
                chat.CanSteer = false;
                chat.FocusSummary(hidden);
                chat.SetProgress(_toolProgress);
            }
            if (!accepted && originalDraft != null) await SaveDraftAsync(chat);
        }
    }

    internal async Task StopAsync()
    {
        if (_current.RoomId is { } room)
        {
            if (_gateway == null || !_current.CanStop) return;
            await _gateway.StopGroupAsync(room, _lifetime.Token);
            RefreshActiveGroup();
        }
        else if (_current.Remote && _gateway != null && _current.Id != null)
            await StopGatewayTurnAsync(_current);
        else
        {
            _current.QueuePermit = null;
            _current.Turn?.Cancel();
            if (_current.Codex is { } codex) await ReleaseCodexAsync(codex, false);
        }
    }

    private void ChatMenu(object? sender, RoutedEventArgs e)
    {
        if (_current.RoomId is { } roomId)
        {
            GroupMenu((Control)sender!, _rooms[roomId]);
            return;
        }
        if (_current.Id is not { } id)
        {
            List<(string, Action)> actions = [("New chat", () => Run(FreshAsync)), ("Search chats", () => Search(null, e))];
            AddRecoveryActions(actions);
            Ui.Menu((Control)sender!, actions);
            return;
        }
        ShowMenu((Control)sender!, id);
    }

    private void RowMenu(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ChatRow row } button) ShowMenu(button, row.Id);
    }

    private void ShowMenu(Control control, string id)
    {
        var local = _gateway == null ? _host.Store.Get(id) : null;
        List<(string, Action)> actions = [];
        if (local?.ApiManaged != true) actions.Add(("Rename", () => Run(() => RenameAsync(id))));
        actions.Add((local?.ApiManaged == true ? "Continue privately" : "Branch chat", () => Run(() => BranchByIdAsync(id))));
        if (_gateway != null)
        {
            actions.Add(("Archive", () => Run(async () =>
            {
                await _gateway.ArchiveAsync(id, true, _lifetime.Token);
                ForgetTab(id);
                if (_current.Id == id) await FreshAsync();
                else await RefreshAsync();
            })));
        }
        else if (local is { } row)
        {
            if (!row.ApiManaged)
            {
                AddReadActions(actions, control, id);
                AddColorAction(actions, row);
            }
            if (Bounds.Width >= SplitMinimum && id != _current.Id)
                actions.Add(("Open beside this chat", () => Run(() => SplitAsync(id))));
            actions.Add((row.Pinned ? "Unpin" : "Pin", () => Run(async () =>
            {
                _host.Store.Pin(id, !row.Pinned);
                await RefreshAsync();
            })));
            actions.Add(("Export Markdown", () => Run(() => ExportAsync(id, false))));
            actions.Add(("Copy session link", () => Run(() => Ui.CopyAsync(this, $"@session:{_host.Profile.Name}/{id}"))));
            actions.Add(("Export JSON backup", () => Run(() => ExportAsync(id, true))));
            if (id == _current.Id && _host.Checkpoints(id).Count > 0)
                actions.Add(("File checkpoints", () => Run(() => CheckpointsAsync(false))));
            if (_ownedModel?.SessionId != id && _ownedCodex?.SessionId != id && _open.GetValueOrDefault(id) is not ({ Busy: true } or { WorkingElsewhere: true }))
            {
                var owner = _host;
                if (!row.Archived && !row.ApiManaged)
                {
                    if (LocalRecovery)
                    {
                        try
                        {
                            var choice = owner.Sessions.Capture(id);
                            if (choice.CreatedAt == row.CreatedAt)
                                actions.Add(("Archive", () => Run(() => ArchiveForUndoAsync(choice))));
                        }
                        catch (KeyNotFoundException) { return; }
                    }
                }
                else actions.Add((row.Archived ? "Restore chat" : "Archive", () => Run(async () =>
                {
                    if (_host != owner || _gateway != null) return;
                    _host.ArchiveInteractiveChat(id, !row.Archived);
                    ForgetArchivedChat(id);
                    ForgetTab(id);
                    if (_current.Id == id) await FreshAsync();
                    else await RefreshAsync();
                })));
                actions.Add(("Delete permanently…", () => Run(async () =>
                {
                    if (!await ConfirmAsync("Delete chat", $"Delete “{row.Title}”, its local history and any queued messages? This cannot be undone.", "Delete")) return;
                    _host.DeleteChat(id);
                    ForgetArchivedChat(id);
                    if (_open.TryGetValue(id, out var deleted))
                    {
                        deleted.Browser = null;
                        deleted.SavedText = deleted.Draft = "";
                        deleted.DraftConflict = false;
                        deleted.Files.Clear();
                    }
                    SavedInputs.Remove(_host.Profile, "local", "chat", id);
                    _open.Remove(id);
                    ForgetTab(id);
                    if (_current.Id == id) await FreshAsync();
                    else await RefreshAsync();
                })));
            }
            if (id == _current.Id) AddRecoveryActions(actions);
        }
        Ui.Menu(control, actions);
    }

    private async Task RenameAsync(string id, string? requested = null)
    {
        var host = _host;
        var client = _gateway;
        var token = _lifetime.Token;
        if (client != null && !_open.ContainsKey(id)) await client.ResumeRecentAsync(id, cancellationToken: token);
        var local = client == null ? host.Sessions.Capture(id) : null;
        var remote = client?.PrepareRename(id);
        var title = local?.Title ?? _open.GetValueOrDefault(id)?.Title;
        var name = requested ?? await PromptAsync("Rename chat", "Title", title);
        if (name == null || _closing || _host != host || _gateway != client) return;
        name = SessionTitles.Validate(name);
        if (client != null) await client.RenameAsync(remote!, name, token);
        else host.Sessions.Rename(local!, name);
        if (_closing || _host != host || _gateway != client) return;
        if (_open.TryGetValue(id, out var chat)) chat.Title = name;
        RefreshHeader();
        await RefreshAsync();
    }

    internal void RestoreChat() => Run(async () =>
    {
        if (_current.Id is not { } id || _current.Remote) return;
        _host.ArchiveChat(id, false);
        ForgetArchivedChat(id);
        _showArchived = false;
        await OpenAsync(id);
    });

    internal Task BranchAsync(ChatMessage message, bool edit = false) => _current.Id == null
        ? Task.CompletedTask : BranchByIdAsync(_current.Id, message, edit);

    internal async Task BranchByIdAsync(string id, ChatMessage? message = null, bool edit = false, string? title = null)
    {
        if (edit && message != null && _gateway == null)
        {
            if (id != _current.Id) throw new InvalidOperationException("Reopen the original conversation before editing a prompt.");
            await EditPromptAsync(_current, message);
            return;
        }
        string branch;
        if (_gateway != null)
        {
            if (edit) throw new InvalidOperationException("Use Branch from here on the previous gateway response.");
            var client = _gateway;
            var request = _openRequest;
            if (!_open.ContainsKey(id)) await client.ResumeRecentAsync(id, cancellationToken: _lifetime.Token);
            if (_closing || client != _gateway || request != _openRequest) return;
            GatewayBranch choice = client.PrepareBranch(id, message?.Sequence > 0 ? message.Sequence : null);
            branch = await client.BranchAsync(choice, title, _lifetime.Token);
            if (_closing || client != _gateway || request != _openRequest) return;
        }
        else
        {
            branch = _host.Sessions.Branch(id, message?.Sequence, title).Id;
        }
        await OpenAsync(branch);
    }

    private void ToggleArchive(object? sender, RoutedEventArgs e)
    {
        _showArchived = !_showArchived;
        _rowLimit = PageSize;
        Run(RefreshAsync);
    }

    private void LoadOlder(object? sender, RoutedEventArgs e)
    {
        _rowLimit += PageSize;
        Run(RefreshAsync);
    }

    private void FilterProjects(object? sender, RoutedEventArgs e) => Run(FilterProjectsAsync);

    internal async Task FilterProjectsAsync()
    {
        if (_gateway != null) return;
        var host = _host;
        var projects = await Task.Run(() => host.Store.Projects(_showArchived));
        var named = await Task.Run(() => host.Store.ListProjects());
        if (_host != host || _gateway != null || _closing) return;
        var choices = projects.Select(p => $"{p.Count}   ·   {(p.Workspace.Length == 0 ? "No project" : p.Workspace)}")
            .Concat(named.Select(p => $"Project   ·   {p.Name}   ({p.Slug})"))
            .Prepend("All projects").ToArray();
        if (await PickAsync(this, "Filter chats by project", choices) is not { } choice) return;
        var index = Array.IndexOf(choices, choice);
        _projectFilter = index > 0 && index <= projects.Count ? projects[index - 1].Workspace : null;
        _namedProjectId = index > projects.Count ? named[index - projects.Count - 1].Id : null;
        _rowLimit = PageSize;
        await RefreshAsync();
    }

    private void Search(object? sender, RoutedEventArgs e)
    {
        if (!Sidebar.IsVisible) ToggleSidebar(null, e);
        Query.IsVisible = !Query.IsVisible;
        AgentSection.IsVisible = !Query.IsVisible && Bounds.Height >= 620;
        if (Query.IsVisible) Query.Focus();
        else Query.Text = "";
    }

    private void SearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        _queryTimer.Stop();
        if ((Query.Text?.Trim() ?? "") == _requestedQuery) return;
        _rowLimit = PageSize;
        _queryTimer.Start();
    }

    private async Task ExportAsync(string id, bool json)
    {
        if (json && !await ConfirmAsync("Export a full backup", "The JSON file includes private messages, system instructions, tool arguments and attachments. Keep it private.", "Continue")) return;
        var file = await StorageProvider.SaveFilePickerAsync(new()
        {
            Title = json ? "Export chat backup" : "Export chat as Markdown",
            SuggestedFileName = $"hermes-{DateTime.Now:yyyyMMdd-HHmmss}." + (json ? "json" : "md")
        });
        if (file == null) return;
        var text = await Task.Run(() => json ? _host.Store.ExportJson(id) : _host.Store.ExportMarkdown(id));
        await using var stream = await file.OpenWriteAsync();
        if (stream.CanSeek) stream.SetLength(0);
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(text);
        Status.Text = "Exported " + file.Name;
    }

    private void Import(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Import Hermes history", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Hermes history") { Patterns = ["*.db", "*.sqlite", "*.sqlite3", "*.json", "*.jsonl"] }]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        if (!await ConfirmAsync("Import history", "Copy conversations into this profile? Original files are read only. Imported chats start without project access.", "Import")) return;
        var imported = await Task.Run(() => Path.GetExtension(path).ToLowerInvariant() is ".json" or ".jsonl"
            ? _host.Store.ImportManyJson(File.ReadAllText(path)) : _host.Store.ImportHermes(path));
        if (imported.Count > 0) await OpenAsync(imported[0].Id);
        Status.Text = $"Imported {Ui.Quantity(imported.Count, "chat")}";
    });
}
