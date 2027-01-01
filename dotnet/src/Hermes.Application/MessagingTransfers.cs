using System.Globalization;
using System.Text;
using Hermes.Context;
using Hermes.Messaging;
using Hermes.Storage;

namespace Hermes.Application;

public sealed class MessagingHome
{
    internal MessagingHome(AgentHost owner, TransferHome row) => (Owner, Row) = (owner, row);
    internal AgentHost Owner { get; }
    internal TransferHome Row { get; }
    public string Id => Row.Id;
    public string Profile => Row.Profile;
    public string BotId => Row.Peer.Bot;
    public string SenderId => Row.Peer.Sender;
    public string ChatId => Row.Peer.Chat;
    public string? ThreadId => Row.Peer.Topic;
    public long Revision => Row.Revision;
}

public sealed class MessagingHomeCandidate
{
    internal MessagingHomeCandidate(TransferHome row) => Row = row;
    internal TransferHome Row { get; }
    public string Id => Row.Id;
    public string Profile => Row.Profile;
    public string BotId => Row.Peer.Bot;
    public string SenderId => Row.Peer.Sender;
    public string ChatId => Row.Peer.Chat;
    public string? ThreadId => Row.Peer.Topic;
    public long Revision => Row.Revision;
    public DateTimeOffset ExpiresAt => Row.Expires!.Value;
}

public sealed class MessagingHomeReview
{
    private int _used;
    internal MessagingHomeReview(AgentHost owner, MessagingHomeCandidate candidate, MessagingHome? previous) =>
        (Owner, Candidate, Previous) = (owner, candidate, previous);
    private AgentHost Owner { get; }
    internal bool Take(AgentHost owner) => ReferenceEquals(owner, Owner) && Interlocked.Exchange(ref _used, 1) == 0;
    public MessagingHomeCandidate Candidate { get; }
    public MessagingHome? Previous { get; }
    public string Profile => Candidate.Profile;
    public DateTimeOffset ExpiresAt => Candidate.ExpiresAt;
}

public sealed class MessagingTransferReview
{
    private int _used;
    internal MessagingTransferReview(AgentHost owner, TransferEntry item) => (Home, Item) = (new(owner, item.Home), item);
    internal TransferEntry Item { get; }
    internal bool Take(AgentHost owner) => ReferenceEquals(owner, Home.Owner) && Interlocked.Exchange(ref _used, 1) == 0;
    public string Id => Item.Id;
    public string SourceSessionId => Item.Source.Id;
    public string SourceTitle => Item.Source.Title;
    public MessagingHome Home { get; }
    public DateTimeOffset ExpiresAt => Item.Expires;
    public string Note => Item.Note;
    public string PullReply => AgentHost.PullReply(Item);
}

public sealed class MessagingTransferOffer
{
    internal MessagingTransferOffer(AgentHost owner, TransferEntry item) => (Home, Item) = (new(owner, item.Home), item);
    internal TransferEntry Item { get; }
    public string Id => Item.Id;
    public string SourceSessionId => Item.Source.Id;
    public string SourceTitle => Item.Source.Title;
    public MessagingHome Home { get; }
    public DateTimeOffset ExpiresAt => Item.Expires;
    public bool Pulled => Item.Route != null;
}

public sealed record MessagingTransferStatus(MessagingHome? Home,
    IReadOnlyList<MessagingHomeCandidate> Candidates, MessagingTransferOffer? Offer);

public sealed partial class AgentHost
{
    internal TimeProvider TransferClock { get; init; } = TimeProvider.System;
    internal Func<string, string?> TransferEnvironment { get; init; } = Environment.GetEnvironmentVariable;

    public MessagingTransferStatus TransferStatus()
    {
        var state = Store.Transfers(TransferClock.GetUtcNow());
        return new(state.Home == null ? null : new(this, state.Home),
            Array.AsReadOnly(state.Candidates.Select(c => new MessagingHomeCandidate(c)).ToArray()),
            state.Offer == null ? null : new(this, state.Offer));
    }

    private static InvalidOperationException InvalidTransfer() =>
        new("This handoff is no longer available. Review the current destination and conversation.");

    private DateTimeOffset PermitTransfer(TransferPeer peer)
    {
        Pause.EnsureRunning();
        if (!new TelegramRecipient(peer.Bot, peer.Sender, peer.Chat, peer.Topic).Permitted(TransferEnvironment))
            throw new InvalidOperationException("The private Telegram destination is no longer authorized.");
        return TransferClock.GetUtcNow();
    }

    public MessagingHomeReview ReviewHome(string candidateId)
    {
        var status = TransferStatus();
        var candidate = status.Candidates.SingleOrDefault(c => c.Id == candidateId) ?? throw InvalidTransfer();
        PermitTransfer(candidate.Row.Peer);
        return new(this, candidate, status.Home);
    }

    public MessagingHome PinHome(MessagingHomeReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (!review.Take(this)) throw InvalidTransfer();
        var candidate = review.Candidate.Row;
        return new(this, Store.PinHome(candidate, () => PermitTransfer(candidate.Peer)));
    }

    public void RevokeHome(MessagingHome home)
    {
        ArgumentNullException.ThrowIfNull(home);
        if (!ReferenceEquals(home.Owner, this)) throw InvalidTransfer();
        Store.RevokeHome(home.Row);
    }

    internal static string PullReply(TransferEntry item) =>
        $"Continuation note from the local operator\n\n{item.Note}\n\n" +
        $"To use this note in a new private chat, reply /handoff accept {item.Id}";

    private void CheckTransferNote(string note)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(note);
        if (note.Length > 2000 || Encoding.UTF8.GetByteCount(note) > 4096 ||
            note.Contains("hermes-live:", StringComparison.OrdinalIgnoreCase) ||
            note.Contains("@file:", StringComparison.OrdinalIgnoreCase) ||
            note.Split('\n').Any(line => line.TrimStart().StartsWith('/')) ||
            note.EnumerateRunes().Any(rune => rune.Value != '\n' && Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Surrogate || rune == Rune.ReplacementChar))
            throw new ArgumentException("Enter a plain note up to 2,000 characters and 4,096 UTF-8 bytes without commands, file references or invitations.");
        var secrets = BundleSecrets().Concat(new[] { "TELEGRAM_BOT_TOKEN", "API_SERVER_KEY" }
            .Select(TransferEnvironment).OfType<string>().Where(value => value.Length > 0));
        if (SecretRedactor.Redact(note, secrets) != note)
            throw new ArgumentException("Remove credentials from the continuation note.");
    }

    public MessagingTransferReview ReviewTransfer(string sessionId, string note)
    {
        Pause.EnsureRunning();
        CheckTransferNote(note);
        using var lease = Claim(sessionId);
        var item = Store.PreviewTransfer(sessionId, note, TransferClock.GetUtcNow());
        PermitTransfer(item.Home.Peer);
        return new(this, item);
    }

    public MessagingTransferOffer OfferTransfer(MessagingTransferReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (!review.Take(this)) throw InvalidTransfer();
        using var lease = Claim(review.SourceSessionId);
        CheckTransferNote(review.Note);
        var item = Store.OfferTransfer(review.Item, () => PermitTransfer(review.Item.Home.Peer));
        return new(this, item);
    }

    public void CancelTransfer(MessagingTransferOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        if (!ReferenceEquals(offer.Home.Owner, this)) throw InvalidTransfer();
        Store.CancelTransfer(offer.Item);
    }
}
