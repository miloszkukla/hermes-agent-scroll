using System.Text.Json;
using Avalonia.Controls;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, Submission> _corrections = [];
    private readonly Queue<(string Session, string Input)> _observedInputs = new();

    internal async Task SteerAsync()
    {
        var chat = _current;
        if (!chat.Busy || !chat.CanSteer || chat.Submitting || chat.Id is not { } id) return;
        var draft = chat.Draft;
        if (string.IsNullOrWhiteSpace(draft)) return;
        if (chat.Files.Count != 0) throw new InvalidOperationException("Use a text-only follow-up during a turn.");
        chat.Warning = null;
        chat.Submitting = true;
        try
        {
            if (chat.Remote)
            {
                var client = _gateway ?? throw new InvalidOperationException("Connect to Hermes first.");
                var result = await client.SteerAsync(id, draft.Trim(), _lifetime.Token);
                if (client != _gateway) return;
                if (result.TryGetProperty("status", out var status) && status.GetString() == "queued" &&
                    result.TryGetProperty("submission_id", out var input) && input.GetString() is { Length: > 0 } key)
                {
                    _corrections[id] = new(key, draft, []);
                    if (_observedInputs.Contains((id, key))) AcknowledgeCorrection(chat, key);
                    else if (!chat.Busy) RejectCorrection(chat);
                    else chat.QueueLabel = "Steering…";
                    return;
                }
                if (result.TryGetProperty("delivered", out var delivered) && delivered.ValueKind == JsonValueKind.True)
                {
                    if (chat.Draft == draft) chat.Draft = "";
                }
                else chat.Warning = status.ValueKind == JsonValueKind.String && status.GetString() == "rejected" &&
                    delivered.ValueKind == JsonValueKind.False ? "The gateway declined this follow-up. Your draft was kept."
                    : "Delivery is unconfirmed. Check the conversation before sending again.";
                return;
            }

            if (chat.Steering == null || !chat.Steering.TrySubmit(draft.Trim(), out var receipt))
            {
                chat.Warning = "This turn is finishing or the input limit was reached. Your draft was kept.";
                return;
            }
            chat.FollowUp = receipt;
            chat.QueueLabel = "Pending";
            var saved = await receipt;
            if (saved != null)
            {
                if (chat.Draft == draft) chat.Draft = "";
                await SaveDraftAsync(chat);
            }
            else if (chat.FollowUp != null)
                chat.Warning = "The turn ended before the follow-up was saved. Your draft was kept.";
        }
        catch (Exception ex) when (chat.Remote && ex is IOException or TimeoutException)
        {
            chat.Warning = "Delivery is unconfirmed. Reconnect and review the chat before sending again.";
        }
        finally
        {
            if (!chat.Remote) { chat.FollowUp = null; UpdateLocalQueueLabel(chat); }
            if (!chat.Remote || !_corrections.ContainsKey(id)) chat.Submitting = false;
        }
    }

    private void AcknowledgeCorrection(ChatViewModel chat, string submissionId)
    {
        if (chat.Id is not { } id) return;
        _observedInputs.Enqueue((id, submissionId));
        while (_observedInputs.Count > 64) _observedInputs.Dequeue();
        if (_corrections.GetValueOrDefault(id)?.Id != submissionId) return;
        var correction = _corrections[id];
        _corrections.Remove(id);
        if (chat.Draft == correction.Draft) chat.Draft = "";
        chat.Submitting = false;
        UpdateQueue(chat, chat.Pending, chat.QueueHeld);
    }

    private void RejectCorrection(ChatViewModel chat)
    {
        if (chat.Id != null) _corrections.Remove(chat.Id);
        chat.Submitting = false;
        chat.Warning = "The follow-up could not be confirmed. Check the conversation before sending it again.";
        UpdateQueue(chat, chat.Pending, chat.QueueHeld);
    }

    private void UpdateQueue(ChatViewModel chat, IReadOnlyList<GatewayPending> entries, bool held)
    {
        chat.Pending = entries;
        chat.QueueHeld = held;
        int count = entries.Count(row => row.Status == "queued" || row.Steering);
        chat.QueueLabel = chat.Id != null && _corrections.ContainsKey(chat.Id) ? "Steering…" :
            held ? $"Held · {count}" : count > 0 ? $"Queue · {count}" : chat.CanSteer ? "Queue" : null;
    }

    internal void QueueMenu(Control anchor)
    {
        var chat = _current;
        if (!chat.Remote)
        {
            if (chat.FollowUp is not { } receipt) { LocalQueueMenu(chat, anchor); return; }
            Ui.Menu(anchor, [("Withdraw follow-up", () =>
            {
                if (chat.Steering?.TryWithdraw(receipt) == true)
                {
                    chat.FollowUp = null;
                    UpdateLocalQueueLabel(chat);
                }
                else chat.Warning = "The follow-up has already left the queue.";
            })]);
            return;
        }
        if (_gateway is not { } client || chat.Id is not { } id) return;
        var actions = new List<(string, Action)>();
        void Add(string label, Func<Task> command) => actions.Add((label, () => Run(async () =>
        {
            if (_gateway != client || _current != chat) return;
            await command();
        })));

        if (!chat.Submitting && (!string.IsNullOrWhiteSpace(chat.Draft) || chat.Files.Count > 0))
            Add("Queue draft as a new turn", () => EnqueueAsync(chat));
        if (chat.QueueHeld) Add("Resume queue", () => client.ResumeQueueAsync(id, _lifetime.Token));
        else if (chat.Busy && chat.Pending.Any(p => p.Status == "queued"))
            Add("Stop turn and hold queue", async () =>
            {
                var result = await client.InterruptAsync(id, true, _lifetime.Token);
                if (result.TryGetProperty("hold_stored", out var held) && held.ValueKind == JsonValueKind.False)
                    chat.Warning = "The queue is paused in memory only. Resume it before the gateway restarts.";
            });
        foreach (var item in chat.Pending.Where(p => p.Status == "queued" || p.Steering))
        {
            var title = item.Text.ReplaceLineEndings(" ");
            if (title.Length > 35) title = title[..34] + "…";
            if (string.IsNullOrWhiteSpace(title)) title = "Attachment";
            var receipt = item.AsReceipt(id);
            if (item.Controls.Contains("steer") && chat.CanSteer)
                Add($"Steer · {title}", () => client.SteerQueuedAsync(receipt, _lifetime.Token));
            if (item.Controls.Contains("send_next"))
                Add($"Send next · {title}", () => client.SendQueuedNextAsync(receipt, _lifetime.Token));
            if (item.Controls.Contains("replace"))
                Add($"Edit · {title}", async () =>
                {
                    var text = await PromptAsync("Replace queued input", "Message", item.Text, true);
                    if (text != null) await client.ReplaceQueuedAsync(receipt, text, cancellationToken: _lifetime.Token);
                });
            Add($"Cancel · {title}", () => client.CancelAsync(receipt, _lifetime.Token));
        }
        if (actions.Count == 0) Add("Show queue status", () => ShowTextAsync("Queue", chat.Submitting ?
            "Waiting for confirmation from the gateway." : "Type a message, then choose Queue to send it after the active turn."));
        Ui.Menu(anchor, actions);
    }

    private async Task EnqueueAsync(ChatViewModel chat)
    {
        if (chat.Submitting || chat.Id == null || !chat.Busy && !chat.QueueHeld)
            return;
        chat.Submitting = true;
        bool active = chat.Busy;
        string prior = chat.Activity;
        try
        {
            await SubmitRemoteAsync(chat, chat.Draft.Trim());
        }
        finally
        {
            chat.Submitting = false;
            if (chat.CanPost && active && chat.Activity is "Submitting…" or "Waiting for Hermes…")
            {
                chat.Activity = prior;
                chat.Busy = true;
            }
        }
    }
}
