using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using MailKit.Security;

namespace Hermes.Messaging;

/// <summary>New unread direct mail only, with one account, sender and original message per conversation.</summary>
internal sealed class EmailAdapter(AdapterSettings settings, HttpClient http, MessageLedger ledger, IEmailTransport transport)
    : PlatformAdapter(settings, http, int.MaxValue)
{
    private readonly EmailSettings _mail = settings.Email!;
    private string CursorKey => "email/uid/" + BotId;

    private string MessageKey(string sender, string id) => "email/id/" +
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { BotId, sender, id })));

    internal override async Task IdentifyAsync(CancellationToken token)
    {
        using var inbox = await MailCall(transport.OpenInboxAsync, token).ConfigureAwait(false);
        await MailCall(async inner =>
        {
            await transport.ProbeSenderAsync(inner).ConfigureAwait(false);
            return true;
        }, token).ConfigureAwait(false);
        BotId = _mail.Identity;
        Start(inbox);
    }

    private uint Start(IEmailInbox inbox)
    {
        if (inbox.Validity == 0 || inbox.Next == 0)
            throw new ConfigurationFailure();
        if (ledger.GetCursor(CursorKey)?.Split('/') is [var generation, var first] &&
            uint.TryParse(generation, NumberStyles.None, CultureInfo.InvariantCulture, out uint validity) && validity == inbox.Validity &&
            uint.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out uint next) && next > 0)
        {
            if (next > inbox.Next) throw new ConfigurationFailure();
            return next;
        }
        // Never answer a historical inbox, including after a UIDVALIDITY change.
        Save(inbox.Validity, inbox.Next);
        return inbox.Next;
    }

    private void Save(uint validity, uint next) =>
        ledger.SetCursor(CursorKey, FormattableString.Invariant($"{validity}/{next}"));

    internal override async Task ListenAsync(Action<IncomingMessage> offer, CancellationToken token)
    {
        while (true)
        {
            await PollOnceAsync(offer, token).ConfigureAwait(false);
            ListenerReady?.Invoke();
            await Task.Delay(_mail.PollInterval, token).ConfigureAwait(false);
        }
    }

    internal async Task PollOnceAsync(Action<IncomingMessage> offer, CancellationToken token)
    {
        using var inbox = await MailCall(transport.OpenInboxAsync, token).ConfigureAwait(false);
        uint first = Start(inbox);
        if (first == inbox.Next) return;
        uint last = (uint)Math.Min((long)first + 255, inbox.Next - 1);
        var unread = await MailCall(inner => inbox.UnreadAsync(first, last, inner), token).ConfigureAwait(false);
        int processed = 0;
        foreach (uint uid in unread.Where(id => id >= first && id <= last).Distinct().Order())
        {
            token.ThrowIfCancellationRequested();
            await ReceiveAsync(inbox, uid, offer, token).ConfigureAwait(false);
            // Advance only after successful admission or a deliberate refusal.
            Save(inbox.Validity, uid + 1);
            if (++processed == 32) return;
        }
        Save(inbox.Validity, last + 1);
    }

    private async Task ReceiveAsync(IEmailInbox inbox, uint uid, Action<IncomingMessage> offer, CancellationToken token)
    {
        var headers = await MailCall(inner => inbox.ReadAsync(uid, true, EmailMessage.MaxHeaderBytes, inner), token)
            .ConfigureAwait(false);
        if (EmailMessage.Preflight(headers, Settings) is not { } metadata)
            return;
        string key = MessageKey(metadata.Sender, metadata.MessageId);
        if (ledger.GetCursor(key) != null)
            return;

        // Only references previously seen in this exact account and sender's
        // conversations can join a thread. A mixed history is ambiguous.
        string? root = null;
        foreach (string reference in metadata.References.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (ledger.GetCursor(MessageKey(metadata.Sender, reference)) is not { } known)
                continue;
            if (root != null && known != root)
                return;
            root = known;
        }
        root ??= metadata.MessageId;
        var raw = await MailCall(inner => inbox.ReadAsync(uid, false, EmailMessage.MaxMessageBytes, inner), token)
            .ConfigureAwait(false);
        if (EmailMessage.Body(raw, metadata, Settings) is not { } text)
            return;
        var incoming = new IncomingMessage("email", BotId, metadata.Sender, metadata.Sender, root, metadata.MessageId,
            text, true, false) { EmailSubject = metadata.Subject };
        if (Settings.Permits(incoming, BotId))
        {
            token.ThrowIfCancellationRequested();
            offer(incoming);
            ledger.SetCursor(key, root);
        }
    }

    protected override async Task SendChunkAsync(IncomingMessage message, string text, bool first, CancellationToken token)
    {
        if (!Settings.Permits(message, BotId))
            throw new ConfigurationFailure();
        using var reply = EmailMessage.Reply(_mail, message, text);
        await MailCall(async inner =>
        {
            await transport.SendAsync(reply, inner).ConfigureAwait(false);
            return true;
        }, token).ConfigureAwait(false);
        ledger.SetCursor(MessageKey(message.SenderId, reply.MessageId!), message.ThreadId!);
    }

    private static async Task<T> MailCall<T>(Func<CancellationToken, Task<T>> action, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try { return await action(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (Exception ex) when (ex is AuthenticationException or System.Security.Authentication.AuthenticationException
            or SslHandshakeException or NotSupportedException or ConfigurationFailure)
        {
            throw new ConfigurationFailure();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Server diagnostics can include addresses, credentials or body text.
            throw new IOException("Email service unavailable.");
        }
    }
}
