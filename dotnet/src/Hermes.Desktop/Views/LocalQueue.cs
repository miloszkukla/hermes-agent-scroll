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
        new(_host.Settings, chat.Model, chat.Workspace, PersonalityFor(chat), ids.ToHashSet(StringComparer.Ordinal));

    private void ReloadLocalQueue(ChatViewModel chat)
    {
        if (chat.Remote || chat.Id == null) return;
        chat.LocalQueue = _host.Store.QueuedInputs(chat.Id);
        if (chat.QueuePermit is { } permit && chat.LocalQueue.Any(item => !permit.Ids.Contains(item.Id)))
            chat.QueuePermit = null;
        UpdateLocalQueueLabel(chat);
    }

    private static void UpdateLocalQueueLabel(ChatViewModel chat)
    {
        int count = chat.LocalQueue.Count;
        chat.QueueLabel = chat.FollowUp != null ? "Pending" : count == 0 ? chat.CanSteer ? "Queue" : null :
            chat.QueuePermit == null ? $"Held · {count}" : $"Queue · {count}";
    }

    private void LocalQueueMenu(ChatViewModel chat, Control anchor)
    {
        ReloadLocalQueue(chat);
        var actions = new List<(string, Action)>();
        if (!chat.Archived && !chat.Submitting && (chat.Files.Count != 0 || !string.IsNullOrWhiteSpace(chat.Draft)))
            actions.Add(("Queue draft as a new turn", () => Run(() => QueueLocalDraftAsync(chat))));
        if (chat.LocalQueue.Count > 0)
        {
            actions.Add(("Review saved queue…", () => Run(() => ReviewLocalQueueAsync(chat))));
            if (chat.QueuePermit != null)
                actions.Add(("Hold after this turn", () => { chat.QueuePermit = null; UpdateLocalQueueLabel(chat); }));
            if (chat.Busy)
                actions.Add(("Stop turn and hold queue", () => { chat.QueuePermit = null; chat.Turn?.Cancel(); }));
        }
        if (actions.Count == 0)
            actions.Add(("About the queue", () => Run(() => ShowTextAsync("Queue",
                "Type a message, then choose Queue to send it after the active turn. Each queued message is saved on this device. Stopping or closing pauses the remaining queue."))));
        Ui.Menu(anchor, actions);
    }

    internal async Task QueueLocalDraftAsync(ChatViewModel chat)
    {
        if (chat.Remote || chat.Id == null || !chat.HasComposer || chat.Submitting || _current != chat ||
            _closing || _checkingClose || !chat.CanSteer && chat.LocalQueue.Count == 0) return;
        if (chat.Draft.TrimStart().StartsWith('/'))
            throw new InvalidOperationException("Queue a message. Run slash commands separately.");
        var host = _host;
        var id = chat.Id;
        var draft = chat.Draft;
        var files = chat.Files.ToArray();
        if (!host.Settings.Vision && files.Any(file => file.MediaType.StartsWith("image/")))
            throw new InvalidOperationException("Enable image input before queuing images.");
        var expectedDraft = chat.SavedText ?? "";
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
            var item = await Task.Run(() => host.Store.EnqueueInput(id, draft.Trim(), files, expectedDraft));
            if (chat.Draft == draft) chat.Draft = "";
            chat.SavedText = "";
            foreach (var file in files) chat.Files.Remove(file);
            if (permit != null && chat.Turn is { IsCancellationRequested: false } && !_checkingClose &&
                (chat.QueuePermit == permit || chat.LocalQueue.Count == 0))
            {
                permit.Ids.Add(item.Id);
                chat.QueuePermit = permit;
            }
            ReloadLocalQueue(chat);
            await SaveDraftAsync(chat);
        }
    }

    internal async Task ReviewLocalQueueAsync(ChatViewModel chat)
    {
        if (_current != chat || chat.Remote || chat.Id is not { } id || chat.Submitting) return;
        chat.QueuePermit = null;
        ReloadLocalQueue(chat);
        while (chat.LocalQueue.Count > 0 && !_closing)
        {
            bool changed = false;
            var permit = PermitFor(chat, chat.LocalQueue.Select(item => item.Id));
            var dialog = new Sheet("Review queued messages", chat.Archived ? null : "Resume queue", 680, 660);
            dialog.Cancel.Content = "Keep on hold";
            dialog.Form.Children.Add(Ui.Label($"{permit.Model}  ·  {permit.Settings.Access}  ·  {permit.Settings.BaseUrl}", "section"));
            dialog.Form.Children.Add(Ui.Label(chat.Archived ? "Restore this chat before sending these messages." :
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
                    actions.Children.Add(Ui.Button("Move first", (_, _) => Change(() => _host.Store.PrioritizeInput(id, item.Id))));
                actions.Children.Add(Ui.Button("Edit", async (_, _) =>
                {
                    try
                    {
                        var edit = new Sheet("Edit queued message", "Save message", 600, 410);
                        var input = Ui.Input(item.Text, "Message", 8);
                        edit.Form.Children.Add(input);
                        edit.Save = () =>
                        {
                            var text = input.Text?.Trim() ?? "";
                            if (text.StartsWith('/')) throw new InvalidOperationException("Run slash commands separately.");
                            _host.Store.EditQueuedInput(id, item.Id, text);
                            return Task.CompletedTask;
                        };
                        if (await edit.OpenAsync(dialog, input, _lifetime.Token)) { changed = true; dialog.Close(false); }
                    }
                    catch (Exception ex) { dialog.Fail(ex); }
                }));
                actions.Children.Add(Ui.Button("Remove", (_, _) => Change(() => _host.Store.RemoveQueuedInput(id, item.Id)), "outline"));
                dialog.Form.Children.Add(actions);
            }
            bool resume = await dialog.OpenAsync(this, dialog.Cancel, _lifetime.Token);
            var prior = chat.LocalQueue;
            ReloadLocalQueue(chat);
            if (changed) continue;
            if (!resume || chat.Archived) return;
            if (!prior.Select(item => item.Id).SequenceEqual(chat.LocalQueue.Select(item => item.Id)))
                throw new InvalidOperationException("The queue changed. Review it again before sending.");
            chat.QueuePermit = permit;
            UpdateLocalQueueLabel(chat);
            if (!chat.Busy) await RunLocalTurnsAsync(chat);
            return;
        }
    }

    private async Task RunLocalTurnsAsync(ChatViewModel chat, ChatMessage? initial = null, string? draft = null)
    {
        var host = _host;
        var id = chat.Id!;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        chat.Turn = cts;
        chat.Busy = true;
        chat.Warning = null;
        try
        {
            var success = initial == null || await SendLocalTurnAsync(chat, initial, draft, null, null, cts.Token);
            while (success && !_closing && !_checkingClose && !cts.IsCancellationRequested)
            {
                if (chat.SavingInput is { } saving) await saving;
                if (chat.QueuePermit is not { } permit || _checkingClose || _closing) break;
                ReloadLocalQueue(chat);
                if (chat.QueuePermit != permit || chat.LocalQueue.Count == 0) break;
                var item = chat.LocalQueue[0];
                var session = host.Store.Get(id) ?? throw new InvalidOperationException("This chat is unavailable.");
                if ((session.Model ?? permit.Settings.Model) != permit.Model || session.Workspace != permit.Workspace ||
                    PersonalityFor(chat) != permit.Personality)
                    throw new InvalidOperationException("The chat settings changed. Review the remaining queue.");
                var message = await Task.Run(() => host.Store.QueuedMessage(id, item.Id), cts.Token);
                if (chat.QueuePermit != permit || _closing || _checkingClose) break;
                success = await SendLocalTurnAsync(chat, message, null,
                    new QueueClaim(item.Id, session.Model, session.Workspace), permit.Settings, cts.Token);
            }
        }
        catch (OperationCanceledException) { chat.Warning ??= "Stopped."; }
        catch (Exception ex) { chat.Warning = Ui.Error(ex); }
        finally
        {
            if (chat.SavingInput is { } saving)
            {
                try { await saving; }
                catch (Exception ex) { chat.Warning = Ui.Error(ex); }
            }
            chat.QueuePermit = null;
            chat.Turn = null;
            chat.Busy = false;
            chat.Activity = "";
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
