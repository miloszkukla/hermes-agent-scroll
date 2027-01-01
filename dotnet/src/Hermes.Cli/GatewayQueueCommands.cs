using System.Text;
using Hermes.Application;
using Hermes.Gateway;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    // Only receipts admitted by this terminal or explicitly reviewed for a drain are followed.
    // The owner retains all scheduling and execution authority.
    private sealed class ConnectedQueue(GatewaySnapshot mount)
    {
        public GatewaySnapshot Mount { get; } = mount;
        public List<GatewayReceipt> Follow { get; } = [];
        public string[]? Seen;
        public string? Active;
        public GatewayDiscardReview? UnconfirmedDiscard;
        public long Generation;
        public bool Busy = mount.IsRunning || mount.QueueHeld || mount.Pending.Count != 0;
        public bool Stopping;

        public void Observe(GatewayQueueSnapshot snapshot)
        {
            if (Active != snapshot.ActiveAdmissionId || Generation != snapshot.ExecutionGeneration)
                Stopping = false;
            Active = snapshot.ActiveAdmissionId;
            Generation = snapshot.ExecutionGeneration;
            Busy = UnconfirmedDiscard != null || snapshot.IsRunning || snapshot.QueueHeld || snapshot.Pending.Count > 0;
        }

        public void Observe(GatewayDiscardSnapshot snapshot)
        {
            // A discard review requires an idle execution. Queue positions must be reviewed separately.
            Active = null;
            Stopping = false;
            Seen = null;
            Generation = snapshot.ExecutionGeneration;
            Busy = snapshot.QueueHeld || snapshot.Unknown.Count != 0 || snapshot.Waiting.Count != 0;
        }
    }

    private void ShowConnectedQueue(ConnectedQueue queue, GatewayQueueSnapshot snapshot)
    {
        queue.Observe(snapshot);
        queue.Seen = snapshot.Queued.Select(p => p.AdmissionId).ToArray();
        var secrets = TerminalSecrets();
        bool unresolved = snapshot.Pending.Any(row => row.Status == "unknown");
        diagnostics.WriteLine("Gateway queue   " + (unresolved ? "unresolved" :
            snapshot.QueueHeld ? "held" : snapshot.IsRunning ? "running" : "idle"));
        ShowUnknownAdmissions(snapshot.Pending, secrets);
        if (snapshot.Pending.FirstOrDefault(row => row.AdmissionId == snapshot.ActiveAdmissionId) is { } active)
            diagnostics.WriteLine("Current   " + TerminalText.Visible(active.Text, secrets, 200));
        if (snapshot.Queued.Count == 0) diagnostics.WriteLine("No queued messages.");
        for (int i = 0; i < snapshot.Queued.Count; i++)
        {
            var row = snapshot.Queued[i];
            string files = row.AttachmentCount is > 0 ? $"   [{row.AttachmentCount} files]" : "";
            diagnostics.WriteLine($"{i + 1}. {TerminalText.Visible(row.Text, secrets, 200)}{files}");
        }
        if (unresolved) return;
        if (!snapshot.SupportsQueueUpdates)
            diagnostics.WriteLine("This owner lacks ordered queue updates. Only advertised text replacements are available.");
        else if (!snapshot.CanEdit)
            diagnostics.WriteLine("This source does not allow editing or reordering waiting messages.");
    }

    private async Task<string?> GatewayQueueCommandAsync(GatewayClient client, ConnectedQueue queue, string line,
        bool hasImages, CancellationToken token, GatewayReceipt? running = null)
    {
        try
        {
            if (!Interactive || !LocalTerminal)
                throw new InvalidOperationException("Use queue controls in an interactive terminal.");
            var command = QueueCommand.Parse(line);
            GuardWriteControl(command.Text);
            if (queue.UnconfirmedDiscard != null && command.Action != QueueAction.List)
                throw new InvalidOperationException("Type /discard to check the previous decision before changing this queue.");
            var snapshot = await client.ReadQueueAsync(queue.Mount.Id, token);
            var order = snapshot.Queued.Select(p => p.AdmissionId).ToArray();
            if (command.Action == QueueAction.List || snapshot.Pending.Any(row => row.Status == "unknown"))
            {
                ShowConnectedQueue(queue, snapshot);
                if (command.Action != QueueAction.List)
                    diagnostics.WriteLine("Resolve the lost turn before changing this queue. Nothing was sent.");
                return null;
            }
            if (command.Action == QueueAction.Hold)
            {
                diagnostics.WriteLine(snapshot.QueueHeld ? "The owner is already holding the queue." :
                    "This gateway has no separate hold command. Use /stop to interrupt the current reply and request a hold.");
                return null;
            }
            if (running != null && (running.AdmissionId != snapshot.ActiveAdmissionId ||
                running.ExecutionGeneration is { } generation && generation != snapshot.ExecutionGeneration) ||
                running == null && snapshot.IsRunning &&
                (queue.Active != snapshot.ActiveAdmissionId || queue.Generation != snapshot.ExecutionGeneration) ||
                command.Index != 0 && (queue.Seen == null || !queue.Seen.SequenceEqual(order)))
            {
                ShowConnectedQueue(queue, snapshot);
                throw new InvalidOperationException("Review the current turn and positions before trying again. No change was sent.");
            }
            queue.Observe(snapshot);
            if (command.Index > order.Length || command.Destination > order.Length)
                throw new ArgumentException("Choose a waiting position shown by /q.");
            switch (command.Action)
            {
                case QueueAction.Stop:
                case QueueAction.Steer:
                    await ControlGatewayTurnAsync(client, queue, snapshot, command, token);
                    break;
                case QueueAction.Add:
                    if (running == null && !queue.Busy) return command.Text;
                    if (hasImages)
                        throw new InvalidOperationException("Keep the staged images for an idle gateway prompt. Nothing was added.");
                    if (!snapshot.CanEnqueue)
                        throw new InvalidOperationException("This owner cannot safely append to the current queue. No message was sent.");
                    if (order.Length > 0 && (queue.Seen == null || !queue.Seen.SequenceEqual(order)))
                        ShowConnectedQueue(queue, snapshot);
                    var added = await client.EnqueueAsync(snapshot, command.Text, token);
                    queue.Seen = [.. order, added.AdmissionId];
                    if (running != null && !snapshot.QueueHeld) queue.Follow.Add(added);
                    diagnostics.WriteLine(snapshot.QueueHeld ? "Gateway message held. Use /q drain to review." :
                        running == null ? "Message queued by the gateway. Reopen this chat to read the reply." :
                        "Message queued by the gateway.");
                    break;
                case QueueAction.Drain:
                    if (running != null || snapshot.IsRunning)
                        throw new InvalidOperationException("Wait for the current gateway reply to finish before reviewing a held queue.");
                    await DrainConnectedQueueAsync(client, queue, snapshot, token);
                    break;
                default:
                    await ChangeGatewayQueueAsync(client, queue, snapshot, command, token);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            diagnostics.WriteLine(ex switch
            {
                GatewayRpcException => "The gateway refused this queue action. Check /q before retrying.",
                IOException or TimeoutException => "The gateway result is uncertain. Check /q before retrying. Nothing was retried.",
                NotSupportedException => "This gateway does not support that action on the reviewed queue.",
                _ => SafeError(ex)
            });
        }
        return null;
    }

    private async Task ControlGatewayTurnAsync(GatewayClient client, ConnectedQueue queue, GatewayQueueSnapshot snapshot,
        QueueCommand command, CancellationToken token)
    {
        if (!snapshot.CanControlTurn || queue.Stopping)
            throw new InvalidOperationException("No matching active gateway turn. Nothing was sent.");
        if (command.Action == QueueAction.Steer)
        {
            var reply = await client.SteerAsync(snapshot, command.Text, token);
            diagnostics.WriteLine(JsonField(reply, "status") == "queued" ? "Steering note queued by the gateway." :
                "The gateway did not accept the steering note. No new turn was requested.");
            return;
        }
        if (!snapshot.SupportsQueueHold && snapshot.Queued.Count > 0)
            throw new InvalidOperationException("This gateway cannot preserve waiting messages on stop. No interrupt was sent.");
        await client.InterruptAsync(snapshot, holdQueue: snapshot.SupportsQueueHold, token);
        queue.Stopping = true;
        queue.Follow.Clear();
        diagnostics.WriteLine(snapshot.SupportsQueueHold ? "Requested a stop and queue hold for this gateway turn." :
            "Requested a stop for this gateway turn. This owner does not support queue holds.");
    }

    private async Task ChangeGatewayQueueAsync(GatewayClient client, ConnectedQueue queue, GatewayQueueSnapshot snapshot,
        QueueCommand command, CancellationToken token)
    {
        if (snapshot.Queued.Count == 0)
            throw new InvalidOperationException("No queued messages.");
        if (!snapshot.SupportsQueueUpdates && command.Action == QueueAction.Edit)
        {
            var row = snapshot.Queued[command.Index - 1];
            if (!row.Controls.Contains("replace") || row.AttachmentCount > 0) throw new NotSupportedException();
            if (!await ApproveTerminalSelectionAsync(new("queue_replace", "Move the replacement to the end?",
                $"This owner replaces message {command.Index} by appending its new text at the end of the queue."), token)) return;
            var replacement = await client.ReplaceQueuedAsync(snapshot, row.AdmissionId, command.Text, token);
            queue.Seen = [.. queue.Seen!.Where(id => id != row.AdmissionId), replacement.AdmissionId];
            diagnostics.WriteLine("Replacement accepted at the end of the gateway queue.");
            return;
        }
        if (!snapshot.SupportsQueueUpdates || !snapshot.CanRemove) throw new NotSupportedException();
        if (command.Action == QueueAction.Clear)
        {
            ShowConnectedQueue(queue, snapshot);
            if (!await ConfirmQueueClearAsync(snapshot.Queued.Count, token)) return;
        }
        string Selected() => snapshot.Queued[command.Index - 1].AdmissionId;
        var update = command.Action switch
        {
            QueueAction.Remove => await client.RemoveQueuedAsync(snapshot, Selected(), token),
            QueueAction.Clear => await client.ClearQueueAsync(snapshot, token),
            QueueAction.Move => await client.MoveQueuedAsync(snapshot, Selected(), command.Destination - 1, token),
            QueueAction.Edit => await client.EditQueuedAsync(snapshot, Selected(), command.Text, token),
            _ => throw new NotSupportedException()
        };
        bool following = update.Removed.Any(id => queue.Follow.Any(item => item.AdmissionId == id));
        queue.Follow.RemoveAll(row => update.Removed.Contains(row.AdmissionId));
        if (following && update.Receipt != null) queue.Follow.Add(update.Receipt);
        queue.Seen = update.AdmissionIds.ToArray();
        queue.Follow.Sort((a, b) => Array.IndexOf(queue.Seen, a.AdmissionId).CompareTo(Array.IndexOf(queue.Seen, b.AdmissionId)));
        queue.Busy = snapshot.IsRunning || update.QueueHeld || queue.Seen.Length > 0;
        diagnostics.WriteLine($"Gateway queue updated. {queue.Seen.Length} waiting." + (update.QueueHeld ? " Still held." : ""));
    }

    private async Task DrainConnectedQueueAsync(GatewayClient client, ConnectedQueue queue, GatewayQueueSnapshot snapshot,
        CancellationToken token)
    {
        if (!snapshot.SupportsQueueUpdates) throw new NotSupportedException();
        if (!snapshot.QueueHeld || snapshot.Queued.Count == 0)
            throw new InvalidOperationException("No held gateway messages to review.");
        if (snapshot.Queued.Any(row => row.AttachmentCount != 0))
            throw new InvalidOperationException("Use the owning client to review queued attachments. The gateway queue is still held.");
        var secrets = TerminalSecrets();
        var details = new StringBuilder()
            .AppendLine($"Gateway profile   {LiteralForReview(client.ProfileId ?? "", secrets)}")
            .AppendLine($"Session   {LiteralForReview(snapshot.SessionId, secrets)}")
            .AppendLine($"Model at connection   {LiteralForReview(queue.Mount.Model ?? "(owner default)", secrets)}")
            .AppendLine("The owner controls routing and future scheduling. Queued text is quoted as JSON.");
        for (int i = 0; i < snapshot.Queued.Count; i++)
        {
            GuardWriteControl(snapshot.Queued[i].Text);
            details.AppendLine($"{i + 1}. {LiteralForReview(snapshot.Queued[i].Text, secrets)}");
            CheckQueuePreviewSize(details);
        }
        if (!await ConfirmQueueDrainAsync(snapshot.Queued.Count, details, token))
        {
            diagnostics.WriteLine("No request to release the held queue was sent.");
            return;
        }
        queue.Seen = snapshot.Queued.Select(row => row.AdmissionId).ToArray();
        await RunTurnAsync(snapshot.SessionId, queue.Mount.Model ?? "",
            (callbacks, ct) => GatewayTurnAsync(client, queue, "", [], callbacks, ct, snapshot), false, token);
    }
}
