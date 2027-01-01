using Hermes.Messaging;
using Hermes.Storage;

namespace Hermes.Application;

public sealed partial class MessagingConversations
{
    public Task<MessagingControlResult?> TransferAsync(MessagingTransfer request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        MessagingControlResult? reply;
        try
        {
            if (transferOwner == null || Path.GetFullPath(home) != transferOwner.Profile.Home ||
                new DirectoryInfo(Path.Combine(home, "messaging")).LinkTarget != null)
                throw new InvalidOperationException();
            reply = transferOwner.HandleTransfer(request, () => !Paused && request.Recipient.Permitted(read),
                settings, token);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException
            or KeyNotFoundException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            reply = new("A private handoff is unavailable here. Check with the local operator.");
        }
        return Task.FromResult(reply);
    }
}

public sealed partial class AgentHost
{
    internal MessagingControlResult? HandleTransfer(MessagingTransfer request, Func<bool> enabled,
        Preferences settings, CancellationToken token)
    {
        var address = request.Recipient;
        if (request.JournalId is not { Length: 32 } || !request.JournalId.All(char.IsAsciiHexDigitLower))
            throw InvalidTransfer();
        if (request.SentAtUnixSeconds is not { } sent || sent <= 0) throw InvalidTransfer();
        var peer = new TransferPeer(address.BotId, address.SenderId, address.ChatId, address.ThreadId, request.JournalId);
        DateTimeOffset Authorize()
        {
            token.ThrowIfCancellationRequested();
            if (!enabled() || !request.IsCurrent()) throw InvalidTransfer();
            var time = PermitTransfer(peer);
            if (sent > time.ToUnixTimeSeconds() || time.ToUnixTimeSeconds() - sent > 120) throw InvalidTransfer();
            return time;
        }

        var now = Authorize();
        if (request.Action == TransferAction.RequestHome)
        {
            var candidate = Store.StageHome(peer, request.ActionId, Authorize);
            return new($"Ask the local operator to review destination {candidate.Id} within 15 minutes. " +
                "This request does not change delivery settings.");
        }

        var item = Store.Transfers(now).Offer;
        // Telegram reports whole seconds. A command in the same second as
        // the approval or first disclosure cannot prove it was sent later.
        if (item == null || item.Home.Peer != peer || request.RouteRevision < 0 || sent <= item.Approved ||
            request.Action == TransferAction.Accept &&
            (request.Argument != item.Id || item.Route == null || item.Pulled == null || sent <= item.Pulled))
            throw InvalidTransfer();

        // A successful journal CAS can outlive the source transaction if the
        // process dies. A new explicit accept only retires the spent offer.
        if (request.Action == TransferAction.Accept && request.PublishedSession(item.Id) != null)
        {
            Store.CancelTransfer(item);
            return new("This handoff was already accepted. Your current chat is unchanged.");
        }

        using var source = Claim(item.Source.Id);
        CheckTransferNote(item.Note);
        // Open only the isolated conversation store. A pull or acceptance
        // does not launch a new host, open a routine database or start a model.
        var recipient = new Profile(Path.Combine(Profile.Home, "messaging"), address.ScopeId);
        using var registration = RetentionLease.Register(recipient.Home);
        using var destination = new SessionStore(recipient.SessionsPath, recipient.Name);
        var target = destination.RecipientRoute(request.RouteRevision, request.SessionId,
            initialize: item.Route == null && request.Action == TransferAction.Pull);
        if (request.Action == TransferAction.Pull)
        {
            Store.PullTransfer(item, target, Authorize, () => request.TryDisclose(PullReply(item)));
            return null;
        }
        if (request.Action != TransferAction.Accept) throw InvalidTransfer();

        settings.Validate();
        var route = RouteFor(settings);
        string Create() => destination.CreateTransferOnce(item, settings.Model, route, Authorize);
        bool Publish(string id, Action recheck)
        {
            using var lease = Claim(recipient.Home, id);
            destination.CreateTransferOnce(item, settings.Model, route, Authorize, id, () =>
            {
                recheck();
                return request.TryPublish(item.Id, id, "The note is in a new private chat. Send a message to continue.");
            });
            return true;
        }

        Store.AcceptTransfer(item, target, Authorize, Create, Publish);
        return null;
    }
}
