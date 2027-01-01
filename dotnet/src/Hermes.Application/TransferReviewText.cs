namespace Hermes.Application;

internal enum TransferChoice { Status, Pin, Revoke, Offer, Cancel }

internal readonly record struct TransferCommand(TransferChoice Choice, string? Candidate = null)
{
    internal const string Usage =
        "Use /sethome [approve ID|revoke] or /handoff [telegram|status|cancel]. Enter your note only when prompted.";

    internal static TransferCommand Parse(string name, string argument)
    {
        if (argument.Any(char.IsControl)) throw new ArgumentException(Usage);
        var parts = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string? action = parts.FirstOrDefault()?.ToLowerInvariant();
        bool home = name is "/sethome" or "/set-home";
        if (!home && name != "/handoff") throw new ArgumentException(Usage);
        if (parts.Length == 0 || parts.Length == 1 && action == "status") return new(TransferChoice.Status);
        if (home && parts.Length == 2 && action == "approve" && parts[1].Length == 32 &&
            parts[1].All(c => char.IsAsciiHexDigitLower(c))) return new(TransferChoice.Pin, parts[1]);
        if (parts.Length == 1)
        {
            if (home && action == "revoke") return new(TransferChoice.Revoke);
            if (!home && action == "telegram") return new(TransferChoice.Offer);
            if (!home && action == "cancel") return new(TransferChoice.Cancel);
        }
        throw new ArgumentException(Usage);
    }
}

internal static class TransferReviewText
{
    internal const string NoHome =
        "Use /sethome in an authorized private Telegram chat, then review that request on this device.";
    internal const string NoOffer = "No continuation note is waiting.";
    internal const string Disclaimer =
        "This is a destination for continuation notes only. Scheduled reports and bot access stay unchanged.";
    internal const string Next =
        "Offer saved. Ask the recipient to type /handoff pull in the approved Telegram chat before expiry. No message was sent.";

    internal static string Describe(MessagingHome home) =>
        Peer(home.Profile, home.BotId, home.SenderId, home.ChatId, home.ThreadId) +
        $"\nHome   {home.Id}   ·   revision {home.Revision}";

    internal static string Describe(MessagingHomeCandidate candidate) =>
        Peer(candidate.Profile, candidate.BotId, candidate.SenderId, candidate.ChatId, candidate.ThreadId) +
        $"\nRequest   {candidate.Id}\nExpires   {Time(candidate.ExpiresAt)}";

    private static string Peer(string profile, string bot, string sender, string chat, string? topic) =>
        $"Profile   {profile}\nTelegram bot   {bot}\nSender   {sender}\nPrivate chat   {chat}\nTopic   {topic ?? "Root conversation"}";

    private static string Time(DateTimeOffset value) => FormattableString.Invariant($"{value:yyyy-MM-dd HH:mm:ss zzz}");

    internal static string Describe(MessagingTransferOffer offer) =>
        $"Offer   {offer.Id}\nSource chat   {offer.SourceSessionId}\nExpires   {Time(offer.ExpiresAt)}\n" +
        (offer.Pulled ? "The recipient requested the note. Treat it as disclosed." : "The recipient has not requested the note.");

    internal static string Pin(MessagingHomeReview review) =>
        Describe(review.Candidate) + (review.Previous == null ? "" :
            "\n\nReplaces this destination and invalidates its outstanding offer\n" + Describe(review.Previous)) +
        "\n\n" + Disclaimer;

    internal static string Revoke(MessagingHome home) => Describe(home) +
        "\n\nThis blocks future requests. A previously approved pull may still be in transit and cannot be recalled.";

    internal static string Cancel(MessagingTransferOffer offer) => Describe(offer.Home) + "\n\n" + Describe(offer) +
        "\n\nThis cancels the offer. A previously approved pull may still be in transit and cannot be recalled.";

    internal static string Offer(MessagingTransferReview review) =>
        $"{Describe(review.Home)}\nSource chat   {review.SourceSessionId}\nExpires   {Time(review.ExpiresAt)}\n\n" +
        "This recipient can request the complete message below. The note can then become context in a new " +
        "chat-only conversation. Future requests in that chat can send the note to its model. " +
        "The original session, files and tool permissions stay here.\n\n" +
        "Message available on request\n————————————————————\n" + review.PullReply;
}
