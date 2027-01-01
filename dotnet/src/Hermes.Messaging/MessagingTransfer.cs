using System.Globalization;

namespace Hermes.Messaging;

/// <summary>A direct peer at Telegram's fixed Bot API endpoint. Display names never identify recipients.</summary>
public sealed record TelegramRecipient(string BotId, string SenderId, string ChatId, string? ThreadId)
{
    public string ScopeId => IncomingMessage.Digest("telegram", BotId, SenderId, ChatId, ThreadId);

    public bool Permitted(Func<string, string?>? read = null) => Permitted(read, null);

    internal bool Permitted(Func<string, string?>? read, string? expectedToken)
    {
        if (!Valid) return false;
        read ??= Environment.GetEnvironmentVariable;
        try
        {
            var token = read("TELEGRAM_BOT_TOKEN")?.Trim();
            var allowed = read("TELEGRAM_ALLOWED_USERS");
            if (token is not { Length: > 0 and <= 8192 } || !AdapterSettings.ValidTelegramToken(token) ||
                !token.StartsWith(BotId + ":", StringComparison.Ordinal) || expectedToken != null && token != expectedToken ||
                allowed is not { Length: > 0 and <= 65536 }) return false;
            var users = allowed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return users.All(Positive) && users.Contains(SenderId, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    internal bool Valid => Positive(BotId) && Positive(SenderId) && ChatId == SenderId && BotId != SenderId &&
        (ThreadId == null || Positive(ThreadId) && int.TryParse(ThreadId, NumberStyles.None, CultureInfo.InvariantCulture, out _));

    private static bool Positive(string value) => value is { Length: > 0 and <= 19 } && value[0] != '0' &&
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long number) && number > 0 &&
        number.ToString(CultureInfo.InvariantCulture) == value;

    public override string ToString() => ThreadId == null ? "Telegram private chat" : "Telegram private topic";
}

public enum TransferAction { RequestHome, Pull, Accept }

/// <summary>One live claim. Only a successful TryPublish can select the new isolated conversation.</summary>
public sealed class MessagingTransfer
{
    private readonly Func<bool> _current;
    private readonly Func<string, string, string, bool> _publish;
    private readonly Func<string, string?> _published;
    private readonly Func<string, bool>? _disclose;

    internal MessagingTransfer(TelegramRecipient recipient, string actionId, long routeRevision, string? sessionId,
        TransferAction action, string argument, Func<bool> current, Func<string, string, string, bool> publish,
        Func<string, string?> published, Func<string, bool>? disclose = null, string journalId = "",
        long? sentAtUnixSeconds = null)
    {
        Recipient = recipient;
        ActionId = actionId;
        JournalId = journalId;
        SentAtUnixSeconds = sentAtUnixSeconds;
        RouteRevision = routeRevision;
        SessionId = sessionId;
        Action = action;
        Argument = argument;
        _current = current;
        _publish = publish;
        _published = published;
        _disclose = disclose;
    }

    public TelegramRecipient Recipient { get; }
    public string ActionId { get; }
    public string JournalId { get; }
    public long? SentAtUnixSeconds { get; }
    public long RouteRevision { get; }
    public string? SessionId { get; }
    public TransferAction Action { get; }
    public string Argument { get; }

    public bool IsCurrent() => _current();

    public bool TryDisclose(string reply) => Action == TransferAction.Pull && _disclose?.Invoke(reply) == true;

    public bool TryPublish(string operationId, string sessionId, string reply) =>
        Action == TransferAction.Accept && operationId == Argument && ValidId(operationId) &&
        ValidId(sessionId) && sessionId != SessionId && _publish(operationId, sessionId, reply);

    public string? PublishedSession(string operationId) =>
        Action == TransferAction.Accept && operationId == Argument && ValidId(operationId) ? _published(operationId) : null;

    internal static bool ValidId(string id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigitLower);
}

public delegate Task<MessagingControlResult?> MessagingTransferHandler(MessagingTransfer transfer, CancellationToken cancellationToken);
