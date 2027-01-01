using System.Text.Json;
using Avalonia.Controls;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, Submission> _corrections = [];
    private readonly Queue<(string Session, string Input)> _observedInputs = new();

    internal Task SteerAsync() => SteerAsync(null);

    private async Task SteerAsync(string? payload)
    {
        var chat = _current;
        if (!chat.Busy || !chat.CanSteer || chat.BrowsingInput || chat.Submitting || chat.Id is not { } id) return;
        var draft = chat.Draft;
        if (string.IsNullOrWhiteSpace(draft)) return;
        if (IsSavedGoalControl(payload ?? draft))
        {
            chat.Warning = GoalContractHint;
            return;
        }
        if (payload == null && IsOperatorCommand(draft))
        {
            await OperatorCommandAsync(chat);
            return;
        }
        if (payload == null && IsBundleShortcut(draft))
        {
            chat.Warning = BundleQueueWarning;
            return;
        }
        if (!chat.Remote && HoldNewWork(chat)) return;
        if (chat.Files.Count != 0) throw new InvalidOperationException("Use a text-only follow-up during a turn.");
        chat.Warning = null;
        chat.Submitting = true;
        try
        {
            if (chat.Remote)
            {
                var client = _gateway ?? throw new InvalidOperationException("Connect to Hermes first.");
                var target = await ReadOwnerQueueAsync(chat, client, active: true);
                if (chat.Draft != draft) return;
                var result = await client.SteerAsync(target, payload ?? draft.Trim(), _lifetime.Token);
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

            if (chat.Steering == null || !chat.Steering.TrySubmit(payload ?? draft.Trim(), out var receipt))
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
        RefreshQueueReview(chat, held);
        int count = entries.Count(row => row.Status == "queued" || row.Steering);
        chat.QueueLabel = chat.UnconfirmedDiscard != null ? "Check receipt" : chat.NeedsRecovery ? "Review lost turns" :
            chat.Id != null && _corrections.ContainsKey(chat.Id) ? "Steering…" :
            held ? $"Held · {count}" : count > 0 ? $"Queue · {count}" : chat.CanSteer ? "Queue" : null;
    }

    internal void QueueMenu(Control anchor)
    {
        var chat = _current;
        if (chat.IsGroup)
        {
            Run(() => ReviewGroupQueueAsync(chat));
            return;
        }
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
        if (chat.NeedsRecovery) Run(() => ReviewDiscardAsync(chat));
        else if (_gateway is { } client && chat.Id != null) Run(() => OwnerQueueMenuAsync(anchor, chat, client));
    }

    private async Task EnqueueAsync(ChatViewModel chat, string? payload = null)
    {
        if (chat.NeedsRecovery)
        {
            chat.Warning = RecoveryRequired;
            return;
        }
        if (chat.Submitting || chat.Id == null || payload == null && IsOperatorCommand(chat.Draft) || !chat.Busy && !chat.QueueHeld)
            return;
        if (payload == null && IsBundleShortcut(chat.Draft))
        {
            chat.Warning = BundleQueueWarning;
            return;
        }
        chat.Submitting = true;
        bool active = chat.Busy;
        string prior = chat.Activity;
        try
        {
            if (_gateway is { SupportsQueueUpdates: true } owner && chat.Files.Count == 0)
            {
                var draft = chat.Draft;
                var order = chat.Pending.Where(p => p.Status == "queued" && !p.Steering).Select(p => p.AdmissionId).ToArray();
                var target = await ReadOwnerQueueAsync(chat, owner, active && !chat.QueueHeld, order);
                if (draft != chat.Draft || chat.Files.Count > 0) return;
                if (!target.CanEnqueue)
                    throw new InvalidOperationException("The owner's queue is full or no longer accepts new messages.");
                var receipt = await owner.EnqueueAsync(target, payload ?? draft.Trim(), _lifetime.Token);
                if (receipt.Status != "queued") throw QueueMoved();
                ClearQueueCommand(chat, draft);
                return;
            }
            await SubmitRemoteAsync(chat, payload ?? chat.Draft.Trim());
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
