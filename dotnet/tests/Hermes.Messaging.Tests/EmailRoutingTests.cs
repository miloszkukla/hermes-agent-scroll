using System.Text;
using MimeKit;

namespace Hermes.Messaging.Tests;

public sealed partial class EmailTests
{
    private async Task<EmailAdapter> ConnectAsync(MessageLedger ledger, FixtureMailbox mailbox, AdapterSettings? settings = null)
    {
        var adapter = new EmailAdapter(settings ?? Settings(), _client, ledger, mailbox);
        await adapter.IdentifyAsync(Token);
        return adapter;
    }

    private static async Task<MimeMessage> ReplyAsync(byte[] raw)
    {
        using var buffer = new MemoryStream(raw);
        return await MimeMessage.LoadAsync(buffer, Token);
    }

    [Fact]
    public async Task Host_answers_an_approved_sender_once_with_a_single_plain_text_reply()
    {
        using var ledger = new MessageLedger(Database);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var mailbox = new FixtureMailbox();
        mailbox.OnProbe = () =>
        {
            mailbox.Append(Letter.Create());
            mailbox.Append(Letter.Create());
        };
        var incoming = new List<IncomingMessage>();
        var logs = new List<string>();
        var task = MessagingHost.RunConfiguredAsync([Settings()], ledger, _client,
            (_, _) => Task.FromResult("one"), (_, message, _) =>
            {
                incoming.Add(message);
                return Task.FromResult("Here is the agenda");
            }, stop.Token, logs.Add, emailTransport: mailbox);
        try { await mailbox.Sent.Task.WaitAsync(TimeSpan.FromSeconds(15), Token); }
        finally { await stop.CancelAsync(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        var input = Assert.Single(incoming);
        Assert.Equal("[Subject: Agenda]\n\nhello", input.Text);
        Assert.Equal("one", ledger.GetRoute(input.ScopeId));
        Assert.Equal("owner@example.com", input.SenderId);
        Assert.Equal(input.ChatId, input.SenderId);
        Assert.Equal("one@example.com", input.ThreadId);
        Assert.True(input.Direct);
        byte[] raw = Assert.Single(mailbox.Outgoing);
        using var reply = await ReplyAsync(raw);
        Assert.Equal(input.SenderId, Assert.Single(reply.To.Mailboxes).Address);
        Assert.Equal("hermes@bot.test", Assert.Single(reply.From.Mailboxes).Address);
        Assert.Empty(reply.Cc);
        Assert.Empty(reply.Bcc);
        Assert.Empty(reply.ReplyTo);
        Assert.Equal("Here is the agenda", reply.TextBody?.Trim());
        Assert.Null(reply.HtmlBody);
        Assert.Equal("Re: Agenda", reply.Subject);
        Assert.Equal(input.EventId, reply.InReplyTo);
        Assert.Equal(input.EventId, Assert.Single(reply.References));
        Assert.Equal("auto-replied", reply.Headers["Auto-Submitted"]);
        Assert.Equal("All", reply.Headers["X-Auto-Response-Suppress"]);
        Assert.Equal("yes", reply.Headers["X-Hermes-Auto-Reply"]);
        Assert.DoesNotContain(Secret, Encoding.UTF8.GetString(raw));
        Assert.DoesNotContain(Secret, string.Join('\n', logs));
        Assert.DoesNotContain("owner@example.com", string.Join('\n', logs));
        Assert.DoesNotContain("Agenda", string.Join('\n', logs));
    }

    [Fact]
    public async Task Only_approved_new_unread_messages_can_trigger_a_full_download()
    {
        using var ledger = new MessageLedger(Database);
        var mailbox = new FixtureMailbox();
        mailbox.Append(Letter.Create("history@example.com"));
        var env = EnvironmentForMail();
        env["EMAIL_ALLOWED_USERS"] += ",noreply@example.com";
        var adapter = await ConnectAsync(ledger, mailbox, Settings(env));
        mailbox.Append(Letter.Create("alreadyread@example.com"), unread: false);
        mailbox.Append(Letter.Create(sender: "unknown@example.com"));
        mailbox.Append(Letter.Create(to: "someone@bot.test"));
        mailbox.Append(Letter.Create(sender: "hermes@bot.test"));
        mailbox.Append(Letter.Create(sender: "noreply@example.com"));
        mailbox.Append(Letter.Create(sender: "owner@example.com>, Friend <friend@example.com"));
        mailbox.Append(Letter.Create(extra: "Auto-Submitted: auto-replied"));
        mailbox.Append(Letter.Create(auth: null));
        mailbox.Append(Letter.Create() with { Headers = new byte[65_537] });
        mailbox.Append(Letter.Create() with { Body = Letter.Create(sender: "friend@example.com").Body });
        mailbox.Append(Letter.Create() with { Body = Letter.Create(subject: "changed").Body });
        mailbox.Append(Letter.Create() with { Body = new byte[1_048_577] });
        mailbox.Append(Letter.Create());
        mailbox.Append(Letter.Create());
        var received = new List<IncomingMessage>();
        await adapter.PollOnceAsync(received.Add, Token);
        await adapter.PollOnceAsync(received.Add, Token);
        Assert.Equal(Enumerable.Range(3, 13).Select(i => (uint)i), mailbox.HeaderReads);
        Assert.Equal(new uint[] { 11, 12, 13, 14 }, mailbox.BodyReads);
        Assert.Equal("one@example.com", Assert.Single(received).EventId);
    }

    [Fact]
    public async Task Restart_resumes_an_existing_thread_but_never_joins_two_subjects_senders_or_accounts()
    {
        var mailbox = new FixtureMailbox();
        var received = new List<IncomingMessage>();
        using (var ledger = new MessageLedger(Database))
        {
            var adapter = await ConnectAsync(ledger, mailbox);
            mailbox.Append(Letter.Create());
            mailbox.Append(Letter.Create("two@example.com"));
            await adapter.PollOnceAsync(received.Add, Token);
            await adapter.SendAsync(received[0], "answer", Token);
        }
        using var answer = await ReplyAsync(Assert.Single(mailbox.Outgoing));
        string replyReference = $"In-Reply-To: <{answer.MessageId}>";
        mailbox.Append(Letter.Create("one@example.com"));
        mailbox.Append(Letter.Create("three@example.com", subject: "Re: Agenda", extra: replyReference));
        mailbox.Append(Letter.Create("four@example.com", extra: "References: <one@example.com> <three@example.com>"));
        mailbox.Append(Letter.Create("mixed@example.com", extra: "References: <one@example.com> <two@example.com>"));
        mailbox.Append(Letter.Create("five@example.com", sender: "friend@example.com", extra: replyReference));
        mailbox.Append(Letter.Create("one@example.com", sender: "friend@example.com"));
        using var reopened = new MessageLedger(Database);
        var original = await ConnectAsync(reopened, mailbox);
        await original.PollOnceAsync(received.Add, Token);
        Assert.Equal(6, received.Count);
        Assert.Equal(6, mailbox.BodyReads.Count);
        Assert.NotEqual(received[0].ScopeId, received[1].ScopeId);
        Assert.Equal(received[0].ScopeId, received[2].ScopeId);
        Assert.Equal(received[0].ScopeId, received[3].ScopeId);
        Assert.Equal("five@example.com", received[4].ThreadId);
        Assert.NotEqual(received[0].ScopeId, received[5].ScopeId);
        Assert.NotEqual(received[0].Receipt, received[5].Receipt);
        await original.SendAsync(received[2], "another", Token);
        using var followUp = await ReplyAsync(mailbox.Outgoing.Last());
        Assert.Equal("Re: Agenda", followUp.Subject);
        Assert.Equal("three@example.com", followUp.InReplyTo);
        Assert.Equal(new[] { "one@example.com", "three@example.com" }, followUp.References);

        var env = EnvironmentForMail();
        env["EMAIL_IMAP_HOST"] = "another.bot.test";
        var second = await ConnectAsync(reopened, mailbox, Settings(env));
        mailbox.Append(Letter.Create("three@example.com", extra: replyReference));
        await second.PollOnceAsync(received.Add, Token);
        Assert.Equal("three@example.com", received[6].ThreadId);
        Assert.NotEqual(received[2].ScopeId, received[6].ScopeId);
        await Assert.ThrowsAsync<ConfigurationFailure>(() => second.SendAsync(received[0], "wrong account", Token));
        Assert.Equal(2, mailbox.Outgoing.Count);
    }

    [Fact]
    public async Task Interrupted_reads_and_queue_failures_do_not_skip_the_next_message()
    {
        using var ledger = new MessageLedger(Database);
        var mailbox = new FixtureMailbox();
        var adapter = await ConnectAsync(ledger, mailbox);
        mailbox.Append(Letter.Create());
        mailbox.FailRead = true;
        var received = new List<IncomingMessage>();
        var error = await Assert.ThrowsAsync<IOException>(() => adapter.PollOnceAsync(received.Add, Token));
        Assert.DoesNotContain(Secret, error.ToString());
        mailbox.FailRead = false;
        await Assert.ThrowsAsync<InvalidDataException>(() => adapter.PollOnceAsync(_ => throw new InvalidDataException(), Token));
        await adapter.PollOnceAsync(received.Add, Token);
        Assert.Single(received);
        mailbox.Validity++;
        mailbox.Append(Letter.Create("historical@example.com"));
        await adapter.PollOnceAsync(received.Add, Token);
        Assert.Single(received);
        mailbox.Append(Letter.Create("fresh@example.com"));
        await adapter.PollOnceAsync(received.Add, Token);
        Assert.Equal("fresh@example.com", received[1].EventId);
    }

    [Fact]
    public async Task A_burst_resumes_in_uid_order_after_the_bounded_poll()
    {
        using var ledger = new MessageLedger(Database);
        var mailbox = new FixtureMailbox();
        var adapter = await ConnectAsync(ledger, mailbox);
        for (int i = 0; i < 35; i++)
            mailbox.Append(Letter.Create($"{i}@example.com"));
        var received = new List<IncomingMessage>();
        await adapter.PollOnceAsync(received.Add, Token);
        Assert.Equal(32, received.Count);
        await adapter.PollOnceAsync(received.Add, Token);
        Assert.Equal(Enumerable.Range(0, 35).Select(i => $"{i}@example.com"), received.Select(m => m.EventId));
    }

    [Fact]
    public async Task Revoked_recipients_cannot_receive_queued_answers_and_ambiguous_submissions_never_retry()
    {
        var mailbox = new FixtureMailbox();
        var logs = new List<string>();
        using (var ledger = new MessageLedger(Database))
        {
            var adapter = await ConnectAsync(ledger, mailbox);
            mailbox.Append(Letter.Create());
            mailbox.Append(Letter.Create(sender: "friend@example.com"));
            var received = new List<IncomingMessage>();
            await adapter.PollOnceAsync(received.Add, Token);
            Assert.True(ledger.Enqueue(received[0]));
            var turn = ledger.Take("email", adapter.BotId)!;
            ledger.Ready(turn.Id, "original answer");
            Assert.True(ledger.Enqueue(received[1]));
        }
        var env = EnvironmentForMail();
        env["EMAIL_ALLOWED_USERS"] = "friend@example.com";
        mailbox.FailSend = true;
        int calls = 0;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var ledger = new MessageLedger(Database);
            var adapter = await ConnectAsync(ledger, mailbox, Settings(env));
            var pump = new MessagePump(ledger, adapter, (_, _) => Task.FromResult("one"), (_, _, _) =>
            {
                calls++;
                return Task.FromResult("second answer");
            }, logs.Add);
            await pump.DrainAsync(Token);
        }
        Assert.Equal(1, calls);
        using var sent = await ReplyAsync(Assert.Single(mailbox.Outgoing));
        Assert.Equal("friend@example.com", Assert.Single(sent.To.Mailboxes).Address);
        Assert.Equal("second answer", sent.TextBody?.Trim());
        Assert.Contains("unconfirmed", Assert.Single(logs));
        Assert.DoesNotContain(Secret, logs[0]);
    }

    [Fact]
    public async Task Long_answers_are_shortened_as_a_single_message_without_cutting_surrogates()
    {
        using var ledger = new MessageLedger(Database);
        var mailbox = new FixtureMailbox();
        var adapter = await ConnectAsync(ledger, mailbox);
        mailbox.Append(Letter.Create());
        var received = new List<IncomingMessage>();
        await adapter.PollOnceAsync(received.Add, Token);
        string text = new string('x', 49_980) + "🙂" + new string('y', 80);
        await adapter.SendAsync(Assert.Single(received), text, Token);
        using var sent = await ReplyAsync(Assert.Single(mailbox.Outgoing));
        var answer = sent.TextBody!.Trim().ReplaceLineEndings("\n");
        Assert.EndsWith("[Reply shortened]", answer);
        Assert.DoesNotContain('\ufffd', answer);
        Assert.True(answer.Length <= 50_000);
    }
}
