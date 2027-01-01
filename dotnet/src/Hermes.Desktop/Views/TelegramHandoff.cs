using Avalonia.Automation;
using Avalonia.Controls;
using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string TransferHint =
        "Use /sethome or /handoff in an idle private chat with an empty queue. /topic is a Telegram command. Nothing was sent.";

    private static bool TransferControl(ReadOnlySpan<char> line) =>
        Matches(line, "/handoff") || Matches(line, "/sethome") || Matches(line, "/set-home") || Matches(line, "/topic");

    internal async Task TransferAsync(ChatViewModel chat, string? draft = null)
    {
        if (chat.Submitting) return;
        var host = _host;
        var id = chat.Id;
        var text = chat.Draft;
        var files = chat.Files.ToArray();
        var token = _lifetime.Token;

        bool Current() => CanManageProfile(chat, host) && !token.IsCancellationRequested && chat.Id == id &&
            chat.Draft == text && chat.Files.SequenceEqual(files) && !chat.DraftConflict && chat.LocalQueue.Count == 0 &&
            (id == null || host.Store.Get(id) is { Archived: false, ApiManaged: false } &&
                !host.ChatInUse(id) && host.Store.QueuedInputs(id).Count == 0);
        void Check()
        {
            if (!Current()) throw new InvalidOperationException(TransferHint);
        }

        chat.Submitting = true;
        try
        {
            Check();
            chat.Warning = null;
            var parts = draft?.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
            var command = draft == null || draft == "/" ? new TransferCommand(TransferChoice.Status) :
                TransferCommand.Parse(parts[0].ToLowerInvariant(), parts.ElementAtOrDefault(1) ?? "");
            var state = host.TransferStatus();
            if (command.Choice == TransferChoice.Status)
            {
                command = await ChooseTransferAsync(state, id != null, token);
                Check();
            }

            string? notice = null;
            switch (command.Choice)
            {
                case TransferChoice.Pin:
                    var home = host.ReviewHome(command.Candidate!);
                    if (!await Review("Approve Telegram destination?", "Approve destination", TransferReviewText.Pin(home))) return;
                    host.PinHome(home);
                    notice = "Destination approved. Use /handoff telegram to review a note.";
                    break;
                case TransferChoice.Revoke:
                    if (state.Home == null) throw new InvalidOperationException(TransferReviewText.NoHome);
                    if (!await Review("Revoke Telegram destination?", "Revoke destination", TransferReviewText.Revoke(state.Home))) return;
                    host.RevokeHome(state.Home);
                    notice = "Revoked the private Telegram destination.";
                    break;
                case TransferChoice.Cancel:
                    if (state.Offer == null) throw new InvalidOperationException(TransferReviewText.NoOffer);
                    if (!await Review("Cancel continuation offer?", "Cancel offer", TransferReviewText.Cancel(state.Offer))) return;
                    host.CancelTransfer(state.Offer);
                    notice = "Cancelled the continuation offer.";
                    break;
                case TransferChoice.Offer:
                    if (id == null) throw new InvalidOperationException("Open a saved private conversation first.");
                    if (state.Home == null) throw new InvalidOperationException(TransferReviewText.NoHome);
                    if (state.Offer != null) throw new InvalidOperationException("Review the current offer with /handoff first.");
                    if (!await OfferNoteAsync(state.Home, id, host, Check, token)) return;
                    notice = TransferReviewText.Next;
                    break;
            }
            if (draft != null && Current()) await RestoreCommandDraftAsync(chat, draft.TrimStart());
            if (notice != null && _current == chat && _host == host) chat.ShowNotice(notice);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (chat == _current && host == _host) chat.Warning = Ui.Error(ex);
        }
        finally { chat.Submitting = false; }

        async Task<bool> Review(string title, string action, string details)
        {
            var sheet = new Sheet(title, action, 660, 545);
            ShowReviewText(sheet, details, "Telegram destination", 14);
            if (!await sheet.OpenAsync(this, sheet.Cancel, token)) return false;
            Check();
            return true;
        }
    }

    private async Task<TransferCommand> ChooseTransferAsync(MessagingTransferStatus state, bool saved, CancellationToken token)
    {
        var sheet = new Sheet("Telegram handoff", null, 665, 645);
        TransferCommand result = new(TransferChoice.Status);
        Button Choose(string title, TransferChoice action, string? id = null) =>
            Ui.Button(title, (_, _) =>
            {
                result = new(action, id);
                sheet.Close(true);
            }, "outline");
        var form = sheet.Form.Children;
        form.Add(Ui.Label("Private destination", "section"));
        if (state.Home is { } home)
        {
            form.Add(Ui.Columns(Ui.Label(TransferReviewText.Describe(home)), Choose("Revoke", TransferChoice.Revoke), "*,Auto"));
            if (state.Offer is { } offer)
            {
                form.Add(Ui.Label("Waiting for the recipient", "section"));
                form.Add(Ui.Label(TransferReviewText.Describe(offer)));
                form.Add(Choose("Review cancellation", TransferChoice.Cancel));
            }
            else if (saved) form.Add(Choose("Write a note", TransferChoice.Offer));
            else form.Add(Ui.Label("Open a saved conversation to offer a continuation note.", "muted"));
        }
        else form.Add(Ui.Label(TransferReviewText.NoHome));
        form.Add(Ui.Label(TransferReviewText.Disclaimer, "muted"));
        if (state.Candidates.Count > 0) form.Add(Ui.Label("Recent requests", "section"));
        foreach (var candidate in state.Candidates)
        {
            form.Add(new Separator());
            form.Add(Ui.Columns(Ui.Label(TransferReviewText.Describe(candidate)),
                Choose("Review", TransferChoice.Pin, candidate.Id), "*,Auto"));
        }
        return await sheet.OpenAsync(this, sheet.Cancel, token) ? result : new(TransferChoice.Status);
    }

    private async Task<bool> OfferNoteAsync(MessagingHome home, string id, AgentHost host, Action check, CancellationToken token)
    {
        string note = "";
        string? hint = null;
        while (true)
        {
            check();
            var write = new Sheet("Write a continuation note", "Review note", 685, 610);
            write.Form.Children.Add(Ui.Label(TransferReviewText.Describe(home), "signal"));
            write.Form.Children.Add(Ui.Label("Write only what the recipient may see. Chat history, files and tool permissions stay here. Up to 2,000 characters and 4,096 UTF-8 bytes.", "muted"));
            var box = Ui.Input(note, "What should the next conversation pick up?", 8);
            AutomationProperties.SetName(box, "Continuation note");
            write.Form.Children.Add(box);
            if (hint != null) write.Form.Children.Add(Ui.Label(hint, "banner"));
            if (!await write.OpenAsync(this, box, token)) return false;
            check();
            note = (box.Text ?? "").ReplaceLineEndings("\n");
            MessagingTransferReview review;
            try { review = host.ReviewTransfer(id, note); }
            catch (ArgumentException ex) { hint = Ui.Error(ex); continue; }
            if (review.Home.Id != home.Id || review.Home.Revision != home.Revision)
                throw new InvalidOperationException("The destination changed. Review it again.");

            var confirm = new Sheet("Offer this note on request?", "Make available", 730, 640);
            confirm.Cancel.Content = "Back to edit";
            confirm.Form.Children.Add(Ui.Label("No message is sent now. The approved recipient can read this note by typing /handoff pull.", "muted"));
            ShowReviewText(confirm, TransferReviewText.Offer(review), "Destination and exact recipient message", 17);
            if (!await confirm.OpenAsync(this, confirm.Cancel, token))
            {
                hint = null;
                continue;
            }
            check();
            host.OfferTransfer(review);
            return true;
        }
    }
}
