using Avalonia.Controls;
using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private static InvalidOperationException QueueMoved() =>
        new("The owner changed the turn or queue. Use /q to review it again.");

    private async Task<GatewayQueueSnapshot> ReadOwnerQueueAsync(ChatViewModel chat, GatewayClient client,
        bool active = false, IReadOnlyList<string>? displayed = null)
    {
        if (chat != _current || _gateway != client || chat.Id is not { } id || chat.Removed) throw QueueMoved();
        var generation = chat.RemoteGeneration;
        var started = chat.Pending.FirstOrDefault(entry => entry.Status == "started")?.AdmissionId;
        var queue = await client.ReadQueueAsync(id, _lifetime.Token);
        if (_current != chat || _closing || _gateway != client || chat.Id != id || chat.Removed ||
            displayed != null && !displayed.SequenceEqual(queue.Queued.Select(p => p.AdmissionId)))
            throw QueueMoved();
        if (active && (!chat.Busy || !queue.CanControlTurn || chat.RemoteGeneration != generation ||
            generation != null && queue.ExecutionGeneration != generation ||
            started != null && started != queue.ActiveAdmissionId || generation == null && started == null)) throw QueueMoved();
        return queue;
    }

    private async Task StopGatewayTurnAsync(ChatViewModel chat)
    {
        var client = _gateway ?? throw QueueMoved();
        var target = await ReadOwnerQueueAsync(chat, client, active: true);
        await client.InterruptAsync(target, target.SupportsQueueHold && target.Queued.Count > 0, _lifetime.Token);
    }

    private static QueueRow[] OwnerRows(GatewayQueueSnapshot queue) =>
        queue.Queued.Select(item => new QueueRow(item.AdmissionId, item.Text, item.AttachmentCount > 0 ?
            Ui.Quantity(item.AttachmentCount.Value, "attachment") : null)).ToArray();

    private async Task GatewayQueueCommandAsync(ChatViewModel chat, QueueCommand command, string draft)
    {
        var client = _gateway ?? throw QueueMoved();
        var shown = command.Action == QueueAction.List ? null :
            chat.Pending.Where(p => p.Status == "queued" && !p.Steering).Select(p => p.AdmissionId).ToArray();
        chat.Submitting = true;
        try
        {
            var queue = await ReadOwnerQueueAsync(chat, client, displayed: shown);
            if (chat.Draft != draft) return;
            var rows = OwnerRows(queue);
            if (command.Action == QueueAction.List)
            {
                ClearQueueCommand(chat, draft);
                ShowQueueList(rows, queue.QueueHeld, true);
                return;
            }
            if (rows.Length == 0) throw new InvalidOperationException("No messages are waiting on the owner.");
            CheckReviewedPositions(chat, command, rows.Select(row => row.Id));
            CheckPositions(command, rows.Length);
            var target = command.Index > 0 ? queue.Queued[command.Index - 1] : null;
            bool available = command.Action switch
            {
                QueueAction.Edit => queue.CanEdit || !queue.SupportsQueueUpdates && target!.Controls.Contains("replace"),
                QueueAction.Move => queue.CanEdit,
                QueueAction.Remove or QueueAction.Clear => queue.CanRemove,
                QueueAction.Drain => queue.QueueHeld && queue.SupportsQueueUpdates && queue.SupportsQueueHold,
                _ => false
            };
            if (!available) throw new InvalidOperationException("The connected owner does not support this operation for the current queue.");
            if (command.Action is QueueAction.Clear or QueueAction.Remove && !await ConfirmQueueChangeAsync(command, rows, true))
                return;
            if (command.Action == QueueAction.Edit && !queue.SupportsQueueUpdates &&
                !await ConfirmAsync("Replace this queued message?",
                    "This owner can move the replacement to the end of the queue. Review the order afterward.", "Replace")) return;
            if (_current != chat || _gateway != client || _closing || chat.Removed || chat.Id != queue.SessionId || chat.Draft != draft)
                return;
            switch (command.Action)
            {
                case QueueAction.Drain:
                    if (!await ReviewOwnerQueueAsync(queue, chat, client)) return;
                    break;
                case QueueAction.Clear:
                    await client.ClearQueueAsync(queue, _lifetime.Token);
                    break;
                case QueueAction.Remove:
                    await client.RemoveQueuedAsync(queue, target!.AdmissionId, _lifetime.Token);
                    break;
                case QueueAction.Move:
                    await client.MoveQueuedAsync(queue, target!.AdmissionId, command.Destination - 1, _lifetime.Token);
                    break;
                case QueueAction.Edit:
                    if (WorkspaceReferences.HasReferences(command.Text))
                        throw new InvalidOperationException("Local project references cannot be attached to a gateway edit.");
                    if (queue.SupportsQueueUpdates)
                        await client.EditQueuedAsync(queue, target!.AdmissionId, command.Text, _lifetime.Token);
                    else
                        await client.ReplaceQueuedAsync(queue, target!.AdmissionId, command.Text, _lifetime.Token);
                    break;
            }
            ClearQueueCommand(chat, draft);
            if (chat == _current && client == _gateway && !chat.Removed && _inspector == "Queued messages")
            {
                var updated = await ReadOwnerQueueAsync(chat, client);
                if (_inspector == "Queued messages") ShowQueueList(OwnerRows(updated), updated.QueueHeld, true);
            }
        }
        finally { chat.Submitting = false; }
    }

    private async Task OwnerQueueMenuAsync(Control anchor, ChatViewModel chat, GatewayClient client)
    {
        var queue = await ReadOwnerQueueAsync(chat, client);
        var actions = new List<(string, Action)>();
        void Add(string label, Func<Task> command) => actions.Add((label, () => Run(async () =>
        {
            if (_gateway == client && _current == chat && !chat.Removed) await command();
        })));

        if (!chat.Submitting && !IsOperatorCommand(chat.Draft) && (!string.IsNullOrWhiteSpace(chat.Draft) || chat.Files.Count > 0))
            Add("Queue draft as a new turn", () => EnqueueAsync(chat));
        if (queue.QueueHeld && queue.SupportsQueueUpdates && queue.SupportsQueueHold)
            Add("Review and resume queue", () => ReviewOwnerQueueAsync(queue, chat, client));
        else if (queue.CanControlTurn && queue.SupportsQueueHold && queue.Queued.Count > 0)
            Add("Stop turn and hold queue", async () =>
            {
                var receipt = await client.InterruptAsync(queue, true, _lifetime.Token);
                if (receipt.TryGetProperty("hold_stored", out var held) && held.ValueKind == System.Text.Json.JsonValueKind.False)
                    chat.Warning = "The queue is paused in memory only. Review it before the gateway restarts.";
            });
        foreach (var item in queue.Queued)
        {
            var title = item.Text.ReplaceLineEndings(" ");
            if (title.Length > 35) title = title[..34] + "…";
            if (string.IsNullOrWhiteSpace(title)) title = "Attachment";
            if (queue.SupportsQueueUpdates && item.Controls.Contains("steer") && chat.CanSteer)
                Add($"Steer · {title}", () => client.SteerQueuedAsync(queue, item.AdmissionId, _lifetime.Token));
            if (queue.SupportsQueueUpdates && item.Controls.Contains("send_next"))
                Add($"Send next · {title}", () => client.SendQueuedNextAsync(queue, item.AdmissionId, _lifetime.Token));
            if (queue.CanEdit || !queue.SupportsQueueUpdates && item.Controls.Contains("replace"))
                Add($"Edit · {title}", async () =>
                {
                    var text = await PromptAsync(queue.SupportsQueueUpdates ? "Edit queued message" : "Replace at end of queue",
                        "Message", item.Text, true);
                    if (text == null || _current != chat || _gateway != client) return;
                    CheckQueuedWriteControl(text);
                    if (WorkspaceReferences.HasReferences(text))
                        throw new InvalidOperationException("Local project references cannot be attached to a gateway edit.");
                    if (queue.SupportsQueueUpdates) await client.EditQueuedAsync(queue, item.AdmissionId, text, _lifetime.Token);
                    else await client.ReplaceQueuedAsync(queue, item.AdmissionId, text, _lifetime.Token);
                });
            if (queue.CanRemove) Add($"Remove · {title}", () => client.RemoveQueuedAsync(queue, item.AdmissionId, _lifetime.Token));
        }
        Add("Show queue status", () =>
        {
            ShowQueueList(OwnerRows(queue), queue.QueueHeld, true);
            return Task.CompletedTask;
        });
        Ui.Menu(anchor, actions);
    }

    private async Task<bool> ReviewOwnerQueueAsync(GatewayQueueSnapshot queue, ChatViewModel chat, GatewayClient client)
    {
        var rows = OwnerRows(queue);
        var confirm = new Sheet("Resume the owner’s queue?", "Resume queue", 600, 500);
        confirm.Form.Children.Add(Ui.Label("The owner will send these messages in order. Each reply may incur charges.", "muted"));
        for (int i = 0; i < rows.Length; i++) ShowQueuedRow(confirm.Form, i + 1, rows[i], true);
        if (!await confirm.OpenAsync(this, confirm.Cancel, _lifetime.Token) || _current != chat || _gateway != client) return false;
        await client.ResumeQueueAsync(queue, _lifetime.Token);
        return true;
    }
}
