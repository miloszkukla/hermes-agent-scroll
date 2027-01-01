using System.Text;
using MimeKit;

namespace Hermes.Messaging.Tests;

// Synthetic messages follow tests/gateway/test_email.py. No accounts or sockets.
internal sealed record Letter(byte[] Headers, byte[] Body)
{
    internal const string Pass = "mx.trusted.test; dmarc=pass header.from=example.com";

    internal static Letter Create(string id = "one@example.com", string sender = "owner@example.com",
        string to = "hermes@bot.test", string subject = "Agenda", string text = "hello", string? auth = Pass,
        string extra = "", string type = "text/plain; charset=utf-8")
    {
        var headers = Encoding.UTF8.GetBytes($"From: Owner <{sender}>\r\nTo: Hermes <{to}>\r\n" +
            $"Message-ID: <{id}>\r\nSubject: {subject}\r\n" +
            (auth == null ? "" : $"Authentication-Results: {auth}\r\n") +
            (extra == "" ? "" : extra + "\r\n") + $"Content-Type: {type}\r\n\r\n");
        return new(headers, [.. headers, .. Encoding.UTF8.GetBytes(text)]);
    }
}

internal sealed class FixtureMailbox : IEmailTransport
{
    private readonly Dictionary<uint, Letter> _letters = [];
    private uint _next = 1;

    internal uint Validity { get; set; } = 42;
    internal Action? OnProbe { get; set; }
    internal bool FailRead { get; set; }
    internal bool FailSend { get; set; }
    internal List<uint> HeaderReads { get; } = [];
    internal List<uint> BodyReads { get; } = [];
    internal List<byte[]> Outgoing { get; } = [];
    internal TaskCompletionSource Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void Append(Letter letter, bool unread = true)
    {
        if (unread) _letters[_next] = letter;
        _next++;
    }

    public Task<IEmailInbox> OpenInboxAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult<IEmailInbox>(new Inbox(this));
    }

    public Task ProbeSenderAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        OnProbe?.Invoke();
        return Task.CompletedTask;
    }

    public async Task SendAsync(MimeMessage message, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        await message.WriteToAsync(buffer, token);
        Outgoing.Add(buffer.ToArray());
        if (FailSend) throw new IOException("Synthetic diagnostic " + EmailTests.Secret);
        Sent.TrySetResult();
    }

    private sealed class Inbox(FixtureMailbox mailbox) : IEmailInbox
    {
        public uint Validity { get; } = mailbox.Validity;
        public uint Next { get; } = mailbox._next;

        public Task<IReadOnlyList<uint>> UnreadAsync(uint first, uint last, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<uint>>(mailbox._letters.Keys.Where(id => id >= first && id <= last)
                .Reverse().ToArray());
        }

        public Task<byte[]?> ReadAsync(uint uid, bool headersOnly, int limit, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            (headersOnly ? mailbox.HeaderReads : mailbox.BodyReads).Add(uid);
            if (mailbox.FailRead) throw new IOException("Synthetic diagnostic " + EmailTests.Secret);
            var letter = mailbox._letters[uid];
            byte[] data = headersOnly ? letter.Headers : letter.Body;
            return Task.FromResult(data.Length > limit ? null : data);
        }

        public void Dispose() { }
    }
}
