using Hermes.Application;
using Hermes.Context;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private static void HoldPrivateQueue(Conversation chat)
    {
        chat.Permit = null;
        chat.QueueHeld = true;
    }

    private void ShowPrivateQueue(Conversation chat, IReadOnlyList<QueuedInput> rows)
    {
        chat.SeenQueue = rows.Select(row => row.Id).ToArray();
        if (rows.Count == 0)
        {
            diagnostics.WriteLine("No queued messages.");
            return;
        }
        bool running = chat.Permit?.Order.SequenceEqual(chat.SeenQueue) == true;
        diagnostics.WriteLine(running ? "Queued for this chat. Use /q hold to keep them pending." :
            "Held in this chat. Use /q drain to review and send.");
        var secrets = TerminalSecrets();
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            string text = TerminalText.Visible(AttachedContext.Original(row.Text), secrets, 200);
            string files = row.FileNames.Count == 0 ? "" : $"   [{row.FileNames.Count} files]";
            if (AttachedContext.IsExpanded(row.Text)) files += "   [workspace snapshot]";
            diagnostics.WriteLine($"{i + 1}. {text}{files}");
        }
    }

    private async Task PrivateQueueAsync(Conversation chat, QueueCommand command, CancellationToken token, bool active = false)
    {
        if (!CanReviewLocalInput || !LocalTerminal || !active && _editor?.RestoredSteering == true)
            throw new InvalidOperationException("Use queue controls in an interactive private local chat.");
        GuardWriteControl(command.Text);
        if (command.Action == QueueAction.Steer || !active && command.Action == QueueAction.Stop)
            throw new InvalidOperationException("There is no active turn in this terminal. Nothing was sent.");
        if (command.Action == QueueAction.Stop)
        {
            HoldPrivateQueue(chat);
            if (Interrupt()) diagnostics.WriteLine("Stopping this turn. Queued messages stay on hold.");
            return;
        }

        string? id = chat.Session?.Id;
        var rows = id == null ? Array.Empty<QueuedInput>() : _host.Store.QueuedInputs(id);
        var order = rows.Select(row => row.Id).ToArray();
        if (chat.Permit != null && !chat.Permit.Order.SequenceEqual(order)) HoldPrivateQueue(chat);
        if (command.Action == QueueAction.Add)
        {
            if (!active && (chat.Held != null || chat.ReferenceDraft != null))
                throw new InvalidOperationException("Use /draft or type a replacement before adding another message.");
            if (!active && rows.Count == 0)
            {
                await SubmitConversationAsync(chat, command.Text, token, typedLine: command.Text);
                return;
            }
            await EnqueuePrivateAsync(chat, id!, command.Text, order, active, token);
            return;
        }
        if (command.Action == QueueAction.Hold)
        {
            HoldPrivateQueue(chat);
            diagnostics.WriteLine("Queue held. This does not interrupt the current reply.");
        }
        if (command.Action is QueueAction.List or QueueAction.Hold || rows.Count == 0 || id == null)
        {
            ShowPrivateQueue(chat, rows);
            return;
        }
        if (command.Index != 0 && (chat.SeenQueue == null || !chat.SeenQueue.SequenceEqual(order)))
        {
            HoldPrivateQueue(chat);
            ShowPrivateQueue(chat, rows);
            throw new InvalidOperationException("Review these positions and repeat the command. No messages changed.");
        }
        if (command.Index > rows.Count || command.Destination > rows.Count)
            throw new ArgumentException("Choose a position shown by /q.");
        // A mutation never authorizes the resulting order, even during a drain.
        HoldPrivateQueue(chat);
        switch (command.Action)
        {
            case QueueAction.Drain:
                var permit = await ReviewQueueAsync(chat, id, order, token);
                if (permit == null)
                {
                    diagnostics.WriteLine("Queue held. No additional messages authorized.");
                    return;
                }
                chat.Permit = permit;
                chat.QueueHeld = false;
                chat.SeenQueue = permit.Order;
                if (active) diagnostics.WriteLine("Reviewed messages will run after this turn succeeds.");
                else await DrainPrivateQueueAsync(chat, token);
                return;
            case QueueAction.Edit:
                var edited = await QueueTextAsync(chat, command.Text, "", token);
                if (edited == null) return;
                _host.Store.EditQueuedInput(id, order[command.Index - 1], edited, order);
                break;
            case QueueAction.Move:
                _host.Store.MoveQueuedInput(id, order[command.Index - 1], command.Destination - 1, order);
                break;
            case QueueAction.Remove:
                _host.Store.RemoveQueuedInput(id, order[command.Index - 1], order);
                break;
            case QueueAction.Clear:
                ShowPrivateQueue(chat, rows);
                if (!await ConfirmQueueClearAsync(rows.Count, token)) return;
                _host.Store.ClearQueuedInputs(id, order);
                break;
        }
        ShowPrivateQueue(chat, _host.Store.QueuedInputs(id));
    }

    private Task<bool> ConfirmQueueClearAsync(int count, CancellationToken token) =>
        ApproveTerminalSelectionAsync(new("queue_clear", "Remove all queued messages?",
            $"This permanently removes {count} pending messages and any attached files from the queue."), token);

    private async Task<string?> QueueTextAsync(Conversation chat, string text, string prefix, CancellationToken token)
    {
        if (HasLiveInvitation(prefix + text)) throw new ArgumentException(InvitationRefusal);
        if (!WorkspaceReferences.HasReferences(text)) return prefix + text;
        if (!chat.SelectedWorkspace || chat.Workspace == null)
            throw new InvalidOperationException("Select a local folder with /workspace DIR before referencing files.");
        var review = await _host.ReviewWorkspaceInputAsync(chat.Session?.Id, text, chat.Workspace, chat.Model,
            ApproveReferencesAsync, token, prefix.Length == 0 ? null : prefix);
        if (review == null) diagnostics.WriteLine("Workspace preview declined. The queue is unchanged.");
        if (HasLiveInvitation(review?.Message)) throw new ArgumentException(InvitationRefusal);
        return review?.Message;
    }

    private async Task EnqueuePrivateAsync(Conversation chat, string id, string text, string[] order,
        bool active, CancellationToken token)
    {
        // Attachments, shortcuts and skills on a running prompt already belong to that turn.
        string prefix = active || string.IsNullOrEmpty(chat.Skill) ? "" : chat.Skill + "\n\n";
        var permit = active && !chat.QueueHeld && !_host.Pause.IsPaused && (order.Length == 0 || chat.Permit != null)
            ? chat.Permit ?? QueueDestination(chat, id, order) : null;
        var message = await QueueTextAsync(chat, text, prefix, token);
        if (message == null) return;
        token.ThrowIfCancellationRequested();
        var saved = _host.Store.EnqueueInput(id, message, active ? [] : chat.Files, expectedOrder: order);
        if (!active)
        {
            chat.Files.Clear();
            chat.Skill = null;
        }
        bool showOrder = order.Length > 0 && (chat.SeenQueue == null || !chat.SeenQueue.SequenceEqual(order));
        chat.SeenQueue = [.. order, saved.Id];
        if (permit != null && !_host.Pause.IsPaused)
        {
            chat.Permit = permit with { Order = chat.SeenQueue };
            diagnostics.WriteLine($"Queued message {chat.SeenQueue.Length} after this turn. Use /q hold to keep it pending.");
        }
        else
        {
            HoldPrivateQueue(chat);
            diagnostics.WriteLine($"Message {chat.SeenQueue.Length} held. Use /q drain to review and send.");
        }
        if (showOrder) ShowPrivateQueue(chat, _host.Store.QueuedInputs(id));
    }
}
