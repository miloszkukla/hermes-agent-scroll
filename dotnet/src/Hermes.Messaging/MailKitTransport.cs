using System.Security.Authentication;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;

namespace Hermes.Messaging;

// The adapter owns admission, receipts and routing. Transport implementations
// must use the same read-only mailbox snapshot for search, header and body.
internal interface IEmailTransport
{
    Task<IEmailInbox> OpenInboxAsync(CancellationToken token);
    Task ProbeSenderAsync(CancellationToken token);
    Task SendAsync(MimeMessage message, CancellationToken token);
}

internal interface IEmailInbox : IDisposable
{
    uint Validity { get; }
    uint Next { get; }
    Task<IReadOnlyList<uint>> UnreadAsync(uint first, uint last, CancellationToken token);
    Task<byte[]?> ReadAsync(uint uid, bool headersOnly, int limit, CancellationToken token);
}

internal sealed class MailKitTransport(AdapterSettings settings) : IEmailTransport
{
    private readonly EmailSettings _mail = settings.Email!;

    private async Task ConnectAsync(MailService client, string host, int port, SecureSocketOptions security, CancellationToken token)
    {
        if (security is not (SecureSocketOptions.SslOnConnect or SecureSocketOptions.StartTls))
            throw new ConfigurationFailure();
        client.Timeout = 30_000;
        client.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
        client.CheckCertificateRevocation = true;
        await client.ConnectAsync(host, port, security, token).ConfigureAwait(false);
        if (!client.IsSecure)
            throw new ConfigurationFailure();
        await client.AuthenticateAsync(_mail.Address, settings.Token, token).ConfigureAwait(false);
        if (!client.IsAuthenticated)
            throw new ConfigurationFailure();
    }

    public async Task<IEmailInbox> OpenInboxAsync(CancellationToken token)
    {
        var client = new ImapClient();
        try
        {
            await ConnectAsync(client, _mail.ImapHost, _mail.ImapPort, _mail.ImapSecurity, token).ConfigureAwait(false);
            if (client.Capabilities.Contains(ImapCapability.Id))
            {
                try { await client.IdentifyAsync(new ImapImplementation { Name = "Hermes" }, token).ConfigureAwait(false); }
                catch (ImapCommandException) { }
            }
            await client.Inbox.OpenAsync(FolderAccess.ReadOnly, token).ConfigureAwait(false);
            return new Inbox(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public Task ProbeSenderAsync(CancellationToken token) => SmtpAsync(null, token);
    public Task SendAsync(MimeMessage message, CancellationToken token) => SmtpAsync(message, token);

    private async Task SmtpAsync(MimeMessage? message, CancellationToken token)
    {
        using var client = new SmtpClient();
        await ConnectAsync(client, _mail.SmtpHost, _mail.SmtpPort, _mail.SmtpSecurity, token).ConfigureAwait(false);
        if (message != null)
        {
            // An explicit envelope keeps recipients independent of all original
            // message headers, including Reply-To, Sender, Cc and Bcc.
            var recipient = message.To.Mailboxes.Single();
            if (!settings.Users.Contains(recipient.Address))
                throw new ConfigurationFailure();
            token.ThrowIfCancellationRequested();
            await client.SendAsync(message, new MailboxAddress("", _mail.Address), [recipient], token).ConfigureAwait(false);
        }
        // A failed QUIT cannot undo a successful DATA acknowledgement.
        try { await client.DisconnectAsync(true, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ProtocolException or CommandException or OperationCanceledException) { }
    }

    private sealed class Inbox(ImapClient client) : IEmailInbox
    {
        public uint Validity { get; } = client.Inbox.UidValidity;
        public uint Next { get; } = client.Inbox.UidNext?.Id ?? 0;

        public async Task<IReadOnlyList<uint>> UnreadAsync(uint first, uint last, CancellationToken token)
        {
            var range = new UniqueIdRange(Validity, first, last);
            var uids = await client.Inbox.SearchAsync(range, SearchQuery.NotSeen, token).ConfigureAwait(false);
            return uids.Select(uid => uid.Id).ToArray();
        }

        public async Task<byte[]?> ReadAsync(uint uid, bool headersOnly, int limit, CancellationToken token)
        {
            try
            {
                if (client.Inbox.UidValidity != Validity)
                    throw new IOException("The mailbox identity changed.");
                await using var stream = await client.Inbox.GetStreamAsync(new UniqueId(Validity, uid),
                    headersOnly ? "HEADER" : "", 0, limit + 1, token).ConfigureAwait(false);
                // One byte beyond the limit distinguishes truncation from a complete message.
                if (stream.CanSeek && stream.Length > limit)
                    return null;
                using var buffer = new MemoryStream();
                byte[] chunk = new byte[16_384];
                while (true)
                {
                    int read = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, limit + 1 - (int)buffer.Length)),
                        token).ConfigureAwait(false);
                    if (read == 0) return buffer.ToArray();
                    if (buffer.Length + read > limit) return null;
                    buffer.Write(chunk, 0, read);
                }
            }
            catch (MessageNotFoundException) { return null; }
        }

        public void Dispose() => client.Dispose();
    }
}
