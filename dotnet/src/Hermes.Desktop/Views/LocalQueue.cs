using Avalonia.Controls;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    // Only the current window holds permission to drain the exact IDs the operator submitted or reviewed.
    // The prompts themselves are durable. Reopening a chat never grants permission to run them.
    private LocalQueuePermit PermitFor(ChatViewModel chat, IEnumerable<string> ids) =>
        new(_host.Settings, chat.Model, chat.Workspace, PersonalityFor(chat), ids.ToList());

    private void ReloadLocalQueue(ChatViewModel chat)
    {
        if (chat.Remote || chat.Id == null) return;
        chat.LocalQueue = _host.Store.QueuedInputs(chat.Id);
        UpdateLocalQueueLabel(chat);
    }

    private void UpdateLocalQueueLabel(ChatViewModel chat)
    {
        if (chat.QueuePermit is { } permit && !permit.Ids.SequenceEqual(chat.LocalQueue.Select(item => item.Id)))
            chat.QueuePermit = null;
        int count = chat.LocalQueue.Count;
        RefreshQueueReview(chat, count > 0 && chat.QueuePermit == null);
        chat.QueueLabel = chat.FollowUp != null ? "Pending" : count == 0 ? chat.CanSteer ? "Queue" : null :
            chat.QueuePermit == null ? $"Held · {count}" : $"Queue · {count}";
    }

    private void LocalQueueMenu(ChatViewModel chat, Control anchor)
    {
        ReloadLocalQueue(chat);
        var actions = new List<(string, Action)>();
        if (!chat.Archived && !chat.Submitting && !IsOperatorCommand(chat.Draft) && (chat.Files.Count != 0 || !string.IsNullOrWhiteSpace(chat.Draft)))
            actions.Add(("Queue draft as a new turn", () => Run(() => QueueLocalDraftAsync(chat))));
        if (chat.LocalQueue.Count > 0)
        {
            actions.Add(("Review saved queue…", () => Run(() => ReviewLocalQueueAsync(chat))));
            if (chat.QueuePermit != null)
                actions.Add(("Hold after this turn", () => { chat.QueuePermit = null; UpdateLocalQueueLabel(chat); }));
            if (chat.Busy)
            {
                var turn = chat.Turn;
                var steering = chat.Steering;
                actions.Add(("Stop turn and hold queue", () =>
                {
                    if (_current != chat || chat.Turn != turn || chat.Steering != steering) return;
                    chat.QueuePermit = null;
                    turn?.Cancel();
                }));
            }
        }
        if (actions.Count == 0)
            actions.Add(("About the queue", () => Run(() => ShowTextAsync("Queue",
                "Type a message, then choose Queue to send it after the active turn. Each queued message is saved on this device. Stopping or closing pauses the remaining queue."))));
        Ui.Menu(anchor, actions);
    }

    internal async Task QueueLocalDraftAsync(ChatViewModel chat, string? payload = null)
    {
        if (chat.Codex != null) return;
        if (chat.Remote || chat.Id == null || !chat.HasComposer || chat.BrowsingInput || chat.HasReplyTarget || chat.Submitting || _current != chat ||
            _closing || _checkingClose || !chat.CanSteer && chat.LocalQueue.Count == 0) return;
        if (payload == null && chat.Draft.TrimStart().StartsWith('/'))
            throw new InvalidOperationException("Queue a message. Run slash commands separately.");
        var host = _host;
        var id = chat.Id;
        var draft = chat.Draft;
        var order = chat.LocalQueue.Select(item => item.Id).ToArray();
        var files = chat.Files.ToArray();
        if (!host.Settings.Vision && files.Any(file => file.MediaType.StartsWith("image/")))
            throw new InvalidOperationException("Enable image input before queuing images.");
        var permit = chat.Busy ? chat.QueuePermit ?? (chat.LocalQueue.Count == 0 ? PermitFor(chat, []) : null) : null;
        chat.Submitting = true;
        try
        {
            chat.SavingInput = SaveAsync();
            await chat.SavingInput;
        }
        finally
        {
            chat.SavingInput = null;
            chat.Submitting = false;
        }

        async Task SaveAsync()
        {
            var text = payload ?? draft.Trim();
            if (WorkspaceReferences.HasReferences(text))
            {
                var review = await ReviewInputAsync(chat, text, "Queue snapshot");
                if (review == null) return;
                if (chat.Draft != draft || !chat.Files.SequenceEqual(files))
                    throw new InvalidOperationException("The message changed. Review the selected files again.");
                text = review.Message;
            }
            var expectedDraft = chat.SavedText ?? "";
            var item = await Task.Run(() => host.Store.EnqueueInput(id, text, files, expectedDraft, order));
            if (chat.Draft == draft) chat.Draft = "";
            chat.SavedText = "";
            foreach (var file in files) chat.Files.Remove(file);
            if (host.Pause.IsPaused) chat.QueuePermit = null;
            else if (permit != null && chat.Turn is { IsCancellationRequested: false } && !_checkingClose &&
                (chat.QueuePermit == permit || chat.LocalQueue.Count == 0))
            {
                permit.Ids.Add(item.Id);
                chat.QueuePermit = permit;
            }
            ReloadLocalQueue(chat);
            await SaveDraftAsync(chat, fromQueue: true);
        }
    }

    internal async Task ReviewLocalQueueAsync(ChatViewModel chat)
    {
        if (chat.Codex != null) return;
        if (_current != chat || chat.Remote || chat.Id is not { } id || chat.Submitting) return;
        chat.QueuePermit = null;
        ReloadLocalQueue(chat);
        while (chat.LocalQueue.Count > 0 && !_closing)
        {
            bool changed = false;
            var permit = PermitFor(chat, chat.LocalQueue.Select(item => item.Id));
            bool paused = _host.Pause.IsPaused;
            var dialog = new Sheet("Review queued messages", chat.Archived || paused ? null : "Resume queue", 680, 660);
            dialog.Cancel.Content = "Keep on hold";
            dialog.Form.Children.Add(Ui.Label($"{permit.Model}  ·  {permit.Settings.Access}  ·  {permit.Settings.BaseUrl}", "section"));
            dialog.Form.Children.Add(Ui.Label(chat.Archived ? "Restore this chat before sending these messages." :
                paused ? "New work is paused. After the pause is lifted, review this queue to send the remaining messages." :
                "These inputs are saved locally. Resume to send them in order using this model and the current chat history. Each message starts a separate turn.", "muted"));
            int position = 0;
            foreach (var item in chat.LocalQueue)
            {
                int index = ++position;
                dialog.Form.Children.Add(new Separator());
                dialog.Form.Children.Add(Ui.Label($"MESSAGE {index}", "signal"));
                if (item.Text.Length > 0)
                    dialog.Form.Children.Add(new SelectableTextBlock { Text = item.Text, TextWrapping = TextWrapping.Wrap });
                if (item.FileNames.Count > 0)
                    dialog.Form.Children.Add(Ui.Label("Attached  ·  " + string.Join(", ", item.FileNames), "muted"));
                void Change(Action mutate)
                {
                    try { mutate(); changed = true; dialog.Close(false); }
                    catch (Exception ex) { dialog.Fail(ex); }
                }
                var actions = Ui.Row();
                if (index > 1)
                    actions.Children.Add(Ui.Button("Move first", (_, _) => Change(() => _host.Store.PrioritizeInput(id, item.Id, permit.Ids))));
                actions.Children.Add(Ui.Button("Edit", async (_, _) =>
                {
                    try
                    {
                        var edit = new Sheet("Edit queued message", "Save message", 600, 410);
                        var input = Ui.Input(EditablePrompt(item.Text), "Message", 8);
                        edit.Form.Children.Add(input);
                        edit.Save = async () =>
                        {
                            var text = input.Text?.Trim() ?? "";
                            CheckQueuedOperator(text);
                            if (text.StartsWith('/')) throw new InvalidOperationException("Run slash commands separately.");
                            if (WorkspaceReferences.HasReferences(text))
                            {
                                var review = await ReviewInputAsync(chat, text, "Save snapshot", owner: edit, files: item.FileNames);
                                if (review == null)
                                    throw new InvalidOperationException("The saved queue is unchanged.");
                                if (!edit.IsVisible || text != input.Text?.Trim())
                                    throw new InvalidOperationException("The message changed. Review the selected files again.");
                                text = review.Message;
                            }
                            _host.Store.EditQueuedInput(id, item.Id, text, permit.Ids);
                        };
                        if (await edit.OpenAsync(dialog, input, _lifetime.Token)) { changed = true; dialog.Close(false); }
                    }
                    catch (Exception ex) { dialog.Fail(ex); }
                }));
                actions.Children.Add(Ui.Button("Remove", (_, _) => Change(() => _host.Store.RemoveQueuedInput(id, item.Id, permit.Ids)), "outline"));
                dialog.Form.Children.Add(actions);
            }
            bool resume = await dialog.OpenAsync(this, dialog.Cancel, _lifetime.Token);
            ReloadLocalQueue(chat);
            if (changed) continue;
            if (!resume || chat.Archived) return;
            _host.Pause.EnsureRunning();
            if (!permit.Ids.SequenceEqual(chat.LocalQueue.Select(item => item.Id)))
                throw new InvalidOperationException("The queue changed. Review it again before sending.");
            if (_host.ReviewProvider(id).NeedsConfirmation)
            {
                chat.NeedsProviderReview = true;
                if (_current == chat && !chat.Busy) await ChooseModelAsync();
                return;
            }
            chat.QueuePermit = permit;
            UpdateLocalQueueLabel(chat);
            if (!chat.Busy) await RunLocalTurnsAsync(chat);
            return;
        }
    }

    private async Task RunLocalTurnsAsync(ChatViewModel chat, ChatMessage? initial = null, string? draft = null,
        SessionGoal? goal = null, int? additionalTurns = null, SessionLoop? loop = null, ReviewedWorkspaceInput? workspaceInput = null,
        LiveReplyShare? share = null, FastSelection? fast = null, BrowserConnection? browser = null, ReasoningSelection? reasoning = null,
        RecalledInput? recall = null, ReplySelection? reply = null)
    {
        if (chat.Codex != null) throw new InvalidOperationException(CodexInputHint);
        if (chat.ReplyTarget != reply) throw new InvalidOperationException(ReplyHint);
        if (chat.Browser != browser) throw new InvalidOperationException(ReaderOnly);
        var host = _host;
        var id = chat.Id!;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        chat.Turn = cts;
        chat.Busy = true;
        chat.Warning = null;
        int pendingUpdate = 0;
        void Changed(string session)
        {
            if (session != id || Interlocked.Exchange(ref pendingUpdate, 1) != 0) return;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref pendingUpdate, 0);
                if (_closing || _host != host || chat.Turn != cts) return;
                chat.WorkerVersion++;
                var active = host.Workers(id).Count(w => w.State == WorkerState.Running);
                chat.WorkerLabel = active > 0 ? Ui.Quantity(active, "subagent") : "Subagent results";
            });
        }
        host.WorkersChanged += Changed;
        try
        {
            if (goal != null || loop != null)
            {
                await SendLocalTurnAsync(chat, null, null, null, null, cts.Token, goal, additionalTurns, loop);
                return;
            }
            var success = initial == null || await SendLocalTurnAsync(chat, initial, draft, null, null, cts.Token,
                workspaceInput: workspaceInput, share: share, fast: fast, browser: browser, reasoning: reasoning, recall: recall, reply: reply);
            if (reply != null) return;
            if (browser != null)
            {
                if (!success) chat.Browser = null;
                return;
            }
            while (success && !_closing && !_checkingClose && !cts.IsCancellationRequested)
            {
                if (chat.SavingInput is { } saving) await saving;
                if (chat.QueuePermit is not { } permit || _checkingClose || _closing) break;
                if (host.Pause.IsPaused) break;
                ReloadLocalQueue(chat);
                if (chat.QueuePermit != permit || chat.LocalQueue.Count == 0) break;
                var item = chat.LocalQueue[0];
                var session = host.Store.Get(id) ?? throw new InvalidOperationException("This chat is unavailable.");
                if ((session.Model ?? permit.Settings.Model) != permit.Model || session.Workspace != permit.Workspace ||
                    PersonalityFor(chat) != permit.Personality)
                    throw new InvalidOperationException("The chat settings changed. Review the remaining queue.");
                var order = permit.Ids.ToArray();
                var message = await Task.Run(() => host.Store.QueuedMessage(id, item.Id, order), cts.Token);
                if (chat.QueuePermit != permit || _closing || _checkingClose) break;
                if (IsSavedImageCommand(message.Content)) throw new InvalidOperationException(ImageCommand.Hint);
                if (IsSavedRecoveryCommand(message.Content)) throw new InvalidOperationException(FileRecoveryCommand.Hint);
                if (IsSavedGoalControl(message.Content)) throw new InvalidOperationException(GoalContractHint);
                if (IsSavedToolControl(message.Content)) throw new InvalidOperationException(ToolControlCommand.Hint);
                success = await SendLocalTurnAsync(chat, message, null,
                    new QueueClaim(item.Id, session.Model, session.Workspace, order), permit.Settings, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            if (browser != null) chat.Browser = null;
            chat.Warning ??= "Stopped.";
        }
        catch (Exception ex)
        {
            if (browser != null) chat.Browser = null;
            chat.Warning = Ui.Error(ex);
        }
        finally
        {
            if (browser != null) chat.UpdateReaderLabel();
            host.WorkersChanged -= Changed;
            if (chat.SavingInput is { } saving)
            {
                try { await saving; }
                catch (Exception ex) { chat.Warning = Ui.Error(ex); }
            }
            chat.QueuePermit = null;
            chat.Turn = null;
            chat.Busy = false;
            chat.Activity = "";
            if (goal != null) chat.Goal = host.CurrentGoal(id);
            if (loop != null) chat.Loop = host.CurrentLoop(id);
            ReloadLocalQueue(chat);
            if (_current == chat)
            {
                RefreshHeader();
                Chat.Follow();
            }
            else
            {
                MarkUpdated(chat);
                ViewFor(chat)?.Follow();
            }
            await RefreshAsync();
        }
    }
}
