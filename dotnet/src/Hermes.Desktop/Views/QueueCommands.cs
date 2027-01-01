using Avalonia.Controls;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Context;
using Hermes.Desktop.ViewModels;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task RunQueueCommandAsync(ChatViewModel chat, string draft)
    {
        if (chat != _current || _closing || _checkingClose || chat.Submitting || !chat.HasComposer) return;
        try
        {
            var command = QueueCommand.Parse(draft);
            if (command.Action is QueueAction.Add or QueueAction.Edit or QueueAction.Steer)
                CheckQueuedOperator(command.Text);
            chat.Warning = null;
            if (command.Action == QueueAction.Stop)
            {
                if (!chat.Busy || !chat.CanStop) throw new InvalidOperationException("There is no active turn you can stop.");
                await StopAsync();
                ClearQueueCommand(chat, draft);
                return;
            }
            if (chat.IsGroup)
            {
                if (command.Action != QueueAction.List)
                    throw new InvalidOperationException("Use the room queue for shared group messages.");
                ClearQueueCommand(chat, draft);
                await ReviewGroupQueueAsync(chat);
                return;
            }
            if (chat.NeedsRecovery)
            {
                if (command.Action == QueueAction.List) await ReviewDiscardAsync(chat, draft);
                else chat.Warning = RecoveryRequired;
                return;
            }
            if (command.Action == QueueAction.Steer)
            {
                if (!chat.Busy || !chat.CanSteer || chat.RunsLocalModel)
                    throw new InvalidOperationException("There is no active turn that can accept guidance. Your draft was kept.");
                if (WorkspaceReferences.HasReferences(command.Text))
                    throw new InvalidOperationException("Steering accepts text only. Queue the message to review files.");
                await SteerAsync(command.Text);
                return;
            }
            if (command.Action == QueueAction.Add)
            {
                if (chat.Remote && WorkspaceReferences.HasReferences(command.Text))
                    throw new InvalidOperationException("A gateway queue cannot attach files from this local project.");
                if (chat.RunsLocalModel && (chat.Busy || chat.LocalQueue.Count != 0))
                    throw new InvalidOperationException("The local model handles one prompt at a time. Wait for this turn to finish.");
                if (chat.Remote && (chat.Busy || chat.QueueHeld))
                {
                    await EnqueueAsync(chat, command.Text);
                    return;
                }
                if (!chat.Remote && chat.Id != null)
                {
                    ReloadLocalQueue(chat);
                    if (chat.Busy || chat.LocalQueue.Count > 0)
                    {
                        if (chat.Busy && !chat.CanSteer && chat.LocalQueue.Count == 0)
                            throw new InvalidOperationException("This turn cannot take queued messages yet. Your draft was kept.");
                        await QueueLocalDraftAsync(chat, command.Text);
                        return;
                    }
                }
                await SendComposerAsync(payload: command.Text);
                return;
            }
            if (chat.Id is not { } id || chat.RunsLocalModel)
                throw new InvalidOperationException("There are no queued messages in this chat.");
            if (chat.Files.Count > 0 && command.Action != QueueAction.List)
                throw new InvalidOperationException("Run the queue command separately from staged attachments.");
            if (chat.Remote) await GatewayQueueCommandAsync(chat, command, draft);
            else await PrivateQueueCommandAsync(chat, id, command, draft);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_closing || chat.Removed) return;
            if (!chat.Remote && chat.Id != null && _current == chat) ReloadLocalQueue(chat);
            chat.Warning = chat.Remote && ex is IOException or TimeoutException ?
                "No confirmation from the owner. Review the conversation and queue before trying again." : Ui.Error(ex);
        }
    }

    private static void ClearQueueCommand(ChatViewModel chat, string draft)
    {
        if (chat.Draft == draft) chat.Draft = "";
    }

    private sealed record QueueRow(string Id, string Text, string? Files = null);
    private sealed record QueueReview(ChatViewModel Owner, string[] Order, StackPanel Panel, TextBlock Status);
    private QueueReview? _queueReview;

    private void CheckReviewedPositions(ChatViewModel chat, QueueCommand command, IEnumerable<string> order)
    {
        if (command.Action is QueueAction.Edit or QueueAction.Move or QueueAction.Remove &&
            _queueReview is { } review && review.Owner == chat && !review.Order.SequenceEqual(order))
            throw new InvalidOperationException("The queue changed. Use /q to review the message numbers again.");
    }

    private void RefreshQueueReview(ChatViewModel chat, bool held)
    {
        if (_queueReview is not { } review || review.Owner != chat || chat != _current) return;
        var current = chat.Remote ?
            chat.Pending.Where(p => p.Status == "queued" && !p.Steering).Select(p => p.AdmissionId).ToArray() :
            chat.LocalQueue.Select(item => item.Id).ToArray();
        if (review.Order.SequenceEqual(current) && review.Panel.Children.Contains(review.Status))
        {
            review.Status.Text = held ? "ON HOLD" : "NEXT TURNS";
            return;
        }
        review.Panel.Children.Clear();
        review.Panel.Children.Add(Ui.Label(current.Length == 0 ? "No messages waiting." :
            "The queue changed. Use /q to review the message numbers again.", "muted"));
    }

    private static void CheckPositions(QueueCommand command, int count)
    {
        if (command.Action is QueueAction.Edit or QueueAction.Remove or QueueAction.Move &&
            (command.Index < 1 || command.Index > count ||
                command.Action == QueueAction.Move && (command.Destination < 1 || command.Destination > count)))
            throw new InvalidOperationException(count == 0 ? "This queue is empty." : $"Choose a message from 1 to {count}.");
    }

    private static void ShowQueuedRow(StackPanel panel, int index, QueueRow item, bool full)
    {
        panel.Children.Add(new Separator());
        panel.Children.Add(Ui.Label($"MESSAGE {index}", "signal"));
        var content = item.Text;
        if (!full && content.Length > 1200)
        {
            int end = char.IsHighSurrogate(content[1199]) ? 1199 : 1200;
            content = content[..end] + "…";
        }
        if (content.Length > 0)
            panel.Children.Add(new SelectableTextBlock { Text = content, TextWrapping = TextWrapping.Wrap, LineHeight = 21 });
        if (!string.IsNullOrEmpty(item.Files)) panel.Children.Add(Ui.Label(item.Files, "muted"));
    }

    private void ShowQueueList(IReadOnlyList<QueueRow> rows, bool held, bool remote)
    {
        if (_inspector == "Queued messages") HideInspector();
        if (OpenInspector("Queued messages") is not { } panel) return;
        var status = Ui.Label(held ? "ON HOLD" : "NEXT TURNS", "signal");
        _queueReview = new(_current, rows.Select(row => row.Id).ToArray(), panel, status);
        panel.Children.Add(status);
        panel.Children.Add(Ui.Label(rows.Count == 0 ? "No messages waiting." :
            remote ? "Snapshot from the connected owner. Use /q to refresh." : "Use /q to refresh. Changes hold the queue for review.", "muted"));
        for (int i = 0; i < rows.Count; i++) ShowQueuedRow(panel, i + 1, rows[i], false);
        panel.Children.Add(new Separator());
        panel.Children.Add(Ui.Label(QueueCommand.Help, "muted"));
    }

    private async Task<bool> ConfirmQueueChangeAsync(QueueCommand command, IReadOnlyList<QueueRow> rows, bool remote)
    {
        bool clear = command.Action == QueueAction.Clear;
        var dialog = new Sheet(clear ? "Clear queued messages?" : "Remove this message?",
            clear ? "Clear queue" : "Remove message", 600, 460);
        dialog.Form.Children.Add(Ui.Label(remote ? "Queued on the connected owner" : "Saved on this device", "signal"));
        dialog.Form.Children.Add(Ui.Label("The active turn will continue. Removed drafts cannot be recovered.", "muted"));
        if (clear)
            for (int i = 0; i < rows.Count; i++) ShowQueuedRow(dialog.Form, i + 1, rows[i], true);
        else ShowQueuedRow(dialog.Form, command.Index, rows[command.Index - 1], true);
        return await dialog.OpenAsync(this, dialog.Cancel, _lifetime.Token);
    }

    private async Task PrivateQueueCommandAsync(ChatViewModel chat, string id, QueueCommand command, string draft)
    {
        var host = _host;
        if (command.Action is QueueAction.List or QueueAction.Hold or QueueAction.Drain)
            ReloadLocalQueue(chat);
        var items = chat.LocalQueue;
        var order = items.Select(item => item.Id).ToArray();
        var rows = items.Select(item => new QueueRow(item.Id, item.Text, string.Join(", ", item.FileNames))).ToArray();
        if (command.Action == QueueAction.List)
        {
            ClearQueueCommand(chat, draft);
            ShowQueueList(rows, chat.QueuePermit == null && items.Count > 0, false);
            return;
        }
        if (items.Count == 0) throw new InvalidOperationException("This queue is empty. Use /q to refresh.");
        CheckReviewedPositions(chat, command, order);
        CheckPositions(command, items.Count);
        chat.QueuePermit = null;
        UpdateLocalQueueLabel(chat);
        if (command.Action == QueueAction.Drain)
        {
            ClearQueueCommand(chat, draft);
            await ReviewLocalQueueAsync(chat);
            return;
        }
        if (command.Action is QueueAction.Remove or QueueAction.Clear && !await ConfirmQueueChangeAsync(command, rows, false))
            return;
        var text = command.Text;
        if (command.Action == QueueAction.Edit)
        {
            var target = items[command.Index - 1];
            if (WorkspaceReferences.HasReferences(text))
            {
                var review = await ReviewInputAsync(chat, text, "Save snapshot", files: target.FileNames);
                if (review == null) return;
                text = review.Message;
            }
            else if (AttachedContext.IsExpanded(target.Text))
            {
                // Editing ordinary words must never silently reread a path or discard a frozen selection.
                text += target.Text[AttachedContext.Original(target.Text).Length..];
            }
        }
        if (_current != chat || _closing || _host != host || chat.Id != id || chat.Archived ||
            chat.Draft != draft || chat.Removed) return;
        switch (command.Action)
        {
            case QueueAction.Clear:
                host.Store.ClearQueuedInputs(id, order);
                break;
            case QueueAction.Remove:
                host.Store.RemoveQueuedInput(id, order[command.Index - 1], order);
                break;
            case QueueAction.Edit:
                host.Store.EditQueuedInput(id, order[command.Index - 1], text, order);
                break;
            case QueueAction.Move:
                host.Store.MoveQueuedInput(id, order[command.Index - 1], command.Destination - 1, order);
                break;
            case QueueAction.Hold:
                break;
            default:
                throw new InvalidOperationException("Choose a queue command.");
        }
        ClearQueueCommand(chat, draft);
        ReloadLocalQueue(chat);
        ShowQueueList(chat.LocalQueue.Select(item => new QueueRow(item.Id, item.Text, string.Join(", ", item.FileNames))).ToArray(),
            chat.LocalQueue.Count > 0, false);
    }
}
