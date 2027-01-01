using Hermes.Application;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string TransferRefusal =
        "Use /sethome or /handoff at an idle private terminal. /topic is a Telegram command. Nothing was sent.";

    private async Task TerminalTransferAsync(Conversation chat, string command, string argument, CancellationToken token)
    {
        if (!PrivateWriteTerminal || ReferenceEquals(input, Console.In) && _editor == null)
            throw new InvalidOperationException(TransferRefusal);
        var request = TransferCommand.Parse(command, argument);
        var id = chat.Session?.Id;
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (chat.Session?.Id != id || chat.Permit != null || id != null &&
                (_host.Store.Get(id) is not { ApiManaged: false, Archived: false } ||
                 _host.ChatInUse(id) || _host.Store.QueuedInputs(id).Count != 0))
                throw new InvalidOperationException(TransferRefusal);
        }

        Check();
        var status = _host.TransferStatus();
        switch (request.Choice)
        {
            case TransferChoice.Status:
                diagnostics.WriteLine("Private Telegram handoff");
                PrintTerminalPreview(status.Home == null ? TransferReviewText.NoHome : TransferReviewText.Describe(status.Home));
                foreach (var row in status.Candidates)
                {
                    PrintTerminalPreview("\n" + TransferReviewText.Describe(row));
                    diagnostics.WriteLine("Review with /sethome approve " + row.Id);
                }
                PrintTerminalPreview(status.Offer == null ? TransferReviewText.NoOffer : TransferReviewText.Describe(status.Offer));
                diagnostics.WriteLine(TransferReviewText.Disclaimer);
                diagnostics.WriteLine(TransferCommand.Usage);
                return;
            case TransferChoice.Pin:
                var home = _host.ReviewHome(request.Candidate!);
                if (!await Review("pin_home", "Approve this exact private Telegram destination?", TransferReviewText.Pin(home))) return;
                _host.PinHome(home);
                diagnostics.WriteLine("Approved this private chat for continuation notes.");
                return;
            case TransferChoice.Revoke:
                if (status.Home == null) throw new InvalidOperationException(TransferReviewText.NoHome);
                if (!await Review("revoke_home", "Revoke this private destination?", TransferReviewText.Revoke(status.Home))) return;
                _host.RevokeHome(status.Home);
                diagnostics.WriteLine("Revoked the private destination.");
                return;
            case TransferChoice.Cancel:
                if (status.Offer == null) throw new InvalidOperationException(TransferReviewText.NoOffer);
                if (!await Review("cancel_handoff", "Cancel this offer?", TransferReviewText.Cancel(status.Offer))) return;
                _host.CancelTransfer(status.Offer);
                diagnostics.WriteLine("Cancelled the continuation offer.");
                return;
            case TransferChoice.Offer:
                if (id == null) throw new InvalidOperationException("Open the source chat before offering a note.");
                if (status.Home == null) throw new InvalidOperationException(TransferReviewText.NoHome);
                if (status.Offer != null) throw new InvalidOperationException("Review the existing offer with /handoff status first.");
                PrintTerminalPreview(TransferReviewText.Describe(status.Home));
                diagnostics.WriteLine("Enter one plain line for this recipient. Leave it empty to cancel. No history or files will be attached.");
                diagnostics.Flush();
                DiscardTerminalInput(token);
                var note = await ReadLineAsync(token);
                if (string.IsNullOrWhiteSpace(note)) return;
                Check();
                var review = _host.ReviewTransfer(id, note);
                if (review.Home.Id != status.Home.Id || review.Home.Revision != status.Home.Revision)
                    throw new InvalidOperationException("The destination changed. Review it again.");
                if (!await Review("offer_handoff", "Make this note available to the recipient?", TransferReviewText.Offer(review))) return;
                _host.OfferTransfer(review);
                diagnostics.WriteLine(TransferReviewText.Next);
                return;
        }

        async Task<bool> Review(string operation, string description, string details)
        {
            if (!await ApproveTerminalSelectionAsync(new(operation, description, details), token))
            {
                diagnostics.WriteLine("Declined. No handoff settings or offers changed.");
                return false;
            }
            Check();
            return true;
        }
    }
}
