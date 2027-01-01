namespace Hermes.Messaging;

internal sealed partial class MessagePump
{
    private async Task ProcessTransferAsync(MessageLedger.Work item, CancellationToken token)
    {
        var message = item.Message;
        string outcome = "denied";
        bool live = true;
        bool finished = false;
        bool published = false;
        string? acknowledgment = null;
        var telegram = adapter as TelegramAdapter;
        var recipient = new TelegramRecipient(message.BotId, message.SenderId, message.ChatId, message.ThreadId);
        bool direct = telegram != null && message.Direct;
        bool withheld = item.Reply == MessagingHost.PausedReply;
        bool local = TransferControl.Local(message.Text);

        bool Permitted() => live && !token.IsCancellationRequested && (withheld || local || !Paused) &&
            (direct ? telegram!.Permitted(message, recipient) : adapter.Settings.Permits(message, adapter.BotId));

        bool Current()
        {
            lock (_gate)
                return !finished && acknowledgment == null && Permitted() && ledger.TransferCurrent(item);
        }

        string? Published(string operation)
        {
            lock (_gate)
                return Current() ? ledger.PublishedSession(message.ScopeId, operation) : null;
        }

        bool Publish(string operation, string session, string reply)
        {
            lock (_gate)
            {
                if (!ValidReply(reply) || !Current() || !ledger.BeginTransferSend(item, operation, session, Permitted)) return false;
                published = true;
                acknowledgment = reply;
                return true;
            }
        }

        bool Disclose(string reply)
        {
            lock (_gate)
            {
                if (!ValidReply(reply) || !Current() || !ledger.BeginTransferSend(item, permitted: Permitted)) return false;
                acknowledgment = reply;
                return true;
            }
        }

        bool ValidReply(string? reply) => reply is { Length: > 0 and <= 3500 } && !string.IsNullOrWhiteSpace(reply) &&
            !reply.Contains('\0') && !reply.Contains(adapter.Settings.Token, StringComparison.Ordinal);

        bool MaySend()
        {
            lock (_gate)
                return Permitted() && ledger.TransferCurrent(item, sending: true, published);
        }

        async Task<string?> ReplyAsync()
        {
            if (withheld) return MessagingHost.PausedReply;
            if (!direct) return TransferControl.Unsupported;
            if (message.Text is "/topic" or "/topic status") return telegram!.TopicStatus(recipient);
            if (message.Text == "/topic help") return TransferControl.TopicHelp;
            if (TransferControl.Action(message.Text, out string argument) is not { } action)
                return TransferControl.Usage;
            if (transfer == null) return TransferControl.Unavailable;
            var claim = new MessagingTransfer(recipient, message.Receipt, item.TransferRevision!.Value,
                ledger.GetRoute(message.ScopeId), action, argument, Current, Publish, Published, Disclose, ledger.JournalId,
                message.TransferSentAt);
            if (!Current()) return null;
            MessagingControlResult? result;
            try { result = await transfer(claim, token).ConfigureAwait(false); }
            finally { lock (_gate) finished = true; }
            // The source transaction commits after admission. A handler can report a failed commit
            // as a generic result. Never release the in-memory note on that path.
            if (acknowledgment != null) return result == null ? acknowledgment : null;
            if (action == TransferAction.Pull) return TransferControl.Unavailable;
            // Do not allow the handler to bypass the conditional publish or switch a model or personality.
            return result is { SessionId: null, Model: null, Personality: null } ? result.Reply : TransferControl.Unavailable;
        }

        try
        {
            if (item.TransferRevision == null || message.Voice != null || !Permitted() ||
                item.Reply != null && !withheld || !ledger.TransferCurrent(item, sending: withheld)) return;

            var reply = await ReplyAsync().ConfigureAwait(false);
            lock (_gate)
            {
                if (!ValidReply(reply) || !Permitted()) return;
                if (acknowledgment == null && !withheld && !ledger.BeginTransferSend(item, permitted: Permitted)) return;
                if (!ledger.TransferCurrent(item, sending: true, published)) return;
                outcome = "unknown";
            }

            // No call to the ordinary responder, transcription, conversation factory or report delivery.
            if (direct) await telegram!.SendTransferAsync(recipient, reply!, MaySend, token).ConfigureAwait(false);
            else await adapter.SendAsync(message, reply!, token).ConfigureAwait(false);
            outcome = "sent";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            outcome = "unknown";
            log?.Invoke("Transfer control was interrupted or unconfirmed. Skipping automatic retry.");
        }
        finally
        {
            lock (_gate)
            {
                live = false;
                ledger.Finish(item.Id, outcome);
            }
        }
    }
}
