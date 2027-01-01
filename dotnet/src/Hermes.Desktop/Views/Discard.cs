using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string DiscardQueueWarning =
        "Use /discard directly in the original connected chat. Nothing was queued or sent.";
    private const string RecoveryRequired =
        "Review lost turns with /discard before sending or changing the queue. Your draft was kept.";
    private const string CheckDiscardReceipt =
        "The owner’s decision is unconfirmed. Use /discard to check the original receipt. No automatic retry.";

    internal async Task ReviewDiscardAsync(ChatViewModel chat, string? draft = null)
    {
        if (chat.Submitting) return;
        if (_gateway is not { IsConnected: true } owner || chat.Id is not { } id ||
            !chat.Remote || chat.IsGroup || chat.Removed || chat.Archived || !chat.CanPost)
        {
            chat.Warning = DiscardQueueWarning;
            return;
        }
        var originalDraft = chat.Draft;
        var files = chat.Files.ToArray();
        var token = _lifetime.Token;
        bool Mounted() => !_closing && _gateway == owner && _open.GetValueOrDefault(id) == chat &&
            chat.Id == id && !chat.Removed && !token.IsCancellationRequested;
        bool Current() => Mounted() && !_checkingClose && _current == chat && owner.IsConnected &&
            chat.HasComposer && chat.CanPost && !chat.IsGroup && chat.Draft == originalDraft &&
            chat.Files.SequenceEqual(files) && !_corrections.ContainsKey(id) && !_submissions.ContainsKey(id);

        chat.Submitting = true;
        try
        {
            if (!Current()) throw QueueMoved();
            if (chat.UnconfirmedDiscard is { } pending)
            {
                if (owner != pending.Owner) throw new InvalidOperationException("Reconnect to the original owner to check this receipt.");
                await CheckResolutionAsync(pending.Review);
                return;
            }
            if (chat.Busy || chat.CanSteer) throw new InvalidOperationException("Wait for the connected chat to become idle.");
            var fields = draft?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
            if (fields.Length > 2) throw new ArgumentException("Use /discard or /discard ADMISSION_ID.");
            string? target = fields.Length == 2 && fields[0].Equals("/discard", StringComparison.OrdinalIgnoreCase)
                ? fields[1] : null;
            var snapshot = await owner.ReadDiscardAsync(id, token);
            if (!Current() || chat.Busy || chat.CanSteer) return;
            if (snapshot.Unknown.Count == 0)
            {
                if (chat.NeedsRecovery) await MountChatAsync(owner, id, Mounted);
                if (Current() && !chat.NeedsRecovery)
                {
                    ClearCommand();
                    chat.ShowNotice("The owner reports no lost turns.");
                }
                return;
            }
            if (target == null)
            {
                var sheet = new Sheet("Review lost turns", null, 725, 590);
                sheet.Form.Children.Add(Ui.Label(chat.Title, "section"));
                sheet.Form.Children.Add(Ui.Label("The owner cannot confirm how these turns ended. A turn may have made external changes. Choose one execution to inspect its full scope before deciding.", "muted"));
                foreach (var group in snapshot.Unknown.GroupBy(row => row.ExecutionGeneration))
                {
                    var first = group.First();
                    var button = Ui.Button("Review", (_, _) =>
                    {
                        target = first.AdmissionId;
                        sheet.Close(true);
                    }, "outline");
                    AutomationProperties.SetName(button, "Review execution " + group.Key);
                    sheet.Form.Children.Add(new Separator());
                    sheet.Form.Children.Add(Ui.Columns(Ui.Label($"Execution {group.Key}   ·   {Ui.Quantity(group.Count(), "input")}", "signal"), button, "*,Auto"));
                    foreach (var row in group) sheet.Form.Children.Add(Ui.Label(row.AdmissionId));
                }
                sheet.Form.Children.Add(Ui.Label($"Waiting   {snapshot.Waiting.Count}   ·   Queue {(snapshot.QueueHeld ? "held" : "not held")}", "muted"));
                if (!await sheet.OpenAsync(this, sheet.Cancel, token) || target == null || !Current()) return;
            }
            if (chat.Busy || chat.CanSteer) throw QueueMoved();
            var review = snapshot.Review(target);
            var decision = new Sheet("Resolve lost execution?", "Resolve once", 750, 650);
            decision.Form.Children.Add(Ui.Label(chat.Title, "section"));
            decision.Form.Children.Add(Ui.Label("This affects the whole execution. Waiting work may start immediately. Check other systems for side effects before continuing.", "muted"));
            string Identity(string? value) => value is { Length: > 0 and <= 4096 }
                ? JsonSerializer.Serialize(_host.RedactCredentials(value)) : throw QueueMoved();
            string details = $"Gateway profile   {Identity(owner.ProfileId)}\nOwner   {Identity(owner.InstanceId)}\n{review.Details}";
            ShowReviewText(decision, details, "Execution and queue", 16);
            if (!await decision.OpenAsync(this, decision.Cancel, token)) return;
            if (!Current() || chat.Busy || chat.CanSteer) throw QueueMoved();
            GatewayReceipt receipt;
            try { receipt = await owner.ResolveUnknownAsync(review, token); }
            catch (GatewayDiscardUncertainException)
            {
                if (Mounted()) Hold(review);
                return;
            }
            if (!Mounted()) return;
            // Do not infer the final history or queue state from the selected receipt.
            // A captured answer can be committed and another turn can already be live.
            Hold(review);
            if (await MountChatAsync(owner, id, Mounted) != chat || !Mounted()) return;
            if (review.Group.Any(member => chat.Pending.Any(row => row.AdmissionId == member.AdmissionId)))
                throw new InvalidOperationException(CheckDiscardReceipt);
            chat.UnconfirmedDiscard = null;
            UpdateQueue(chat, chat.Pending, chat.QueueHeld);
            ClearCommand();
            Finished(receipt.Outcome);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Mounted()) chat.Warning = chat.UnconfirmedDiscard == null ? Ui.Error(ex) : CheckDiscardReceipt;
        }
        finally { chat.Submitting = false; }

        void ClearCommand()
        {
            if (draft != null && chat.Draft == draft) chat.Draft = "";
        }

        void Hold(GatewayDiscardReview review)
        {
            chat.UnconfirmedDiscard = (owner, review);
            UpdateQueue(chat, chat.Pending, chat.QueueHeld);
            chat.Warning = CheckDiscardReceipt;
        }

        void Finished(string? outcome)
        {
            string message = outcome switch
            {
                "completed" => "The owner recovered a completed result.",
                "failed" => "The owner recovered a failed result.",
                _ => "The owner marked the execution interrupted."
            };
            chat.ShowNotice(message + " No input was replayed." + (chat.NeedsRecovery
                ? " Other lost turns still need review." : chat.QueueHeld ? " The queue is still held." : ""));
        }

        async Task CheckResolutionAsync(GatewayDiscardReview review)
        {
            var receipts = new List<GatewayReceipt>();
            foreach (var row in review.Group)
            {
                if (!Current()) return;
                receipts.Add(await owner.ReadDiscardReceiptAsync(review, row.AdmissionId, token));
            }
            if (!Current() || await MountChatAsync(owner, id, Mounted) != chat || !Mounted()) return;
            bool lost = receipts.All(receipt => receipt.Status == "unknown");
            bool settled = receipts.All(receipt => receipt.Status == "terminal" && receipt.Outcome == receipts[0].Outcome);
            if (!lost && !settled || review.Group.Any(member =>
                {
                    var row = chat.Pending.SingleOrDefault(p => p.AdmissionId == member.AdmissionId);
                    return lost ? row?.Status != "unknown" || row.ExecutionGeneration != review.ExecutionGeneration ||
                        row.InputId != member.InputId : row != null;
                }))
                throw new InvalidOperationException(CheckDiscardReceipt);
            chat.UnconfirmedDiscard = null;
            UpdateQueue(chat, chat.Pending, chat.QueueHeld);
            ClearCommand();
            if (lost) chat.ShowNotice("The owner still lists this execution as lost. No decision was retried. Review it again with /discard.");
            else Finished(receipts.Single(r => r.AdmissionId == review.AdmissionId).Outcome);
        }
    }
}
