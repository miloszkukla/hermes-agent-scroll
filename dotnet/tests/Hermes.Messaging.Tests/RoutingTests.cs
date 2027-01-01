using static Hermes.Messaging.Tests.Fixture;

namespace Hermes.Messaging.Tests;

public sealed class RoutingTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-messages-");
    private string Database => Path.Combine(_home.FullName, "messaging.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static IncomingMessage Inbound(string eventId, string text = "hello") =>
        new("telegram", "500", "12", "12", null, eventId, text, true, false);

    [Fact]
    public void Identity_changes_for_each_account_sender_chat_and_thread_but_not_for_new_text()
    {
        var message = Inbound("1");
        Assert.Equal(message.ScopeId, Inbound("2", "different").ScopeId);
        Assert.NotEqual(message.ScopeId, (message with { Platform = "discord" }).ScopeId);
        Assert.NotEqual(message.ScopeId, (message with { BotId = "other" }).ScopeId);
        Assert.NotEqual(message.ScopeId, (message with { SenderId = "13" }).ScopeId);
        Assert.NotEqual(message.ScopeId, (message with { ChatId = "14" }).ScopeId);
        Assert.NotEqual(message.ScopeId, (message with { ThreadId = "15" }).ScopeId);
        Assert.Matches("^[a-f0-9]{32}$", message.ScopeId);
    }

    [Fact]
    public async Task Reconnect_continues_the_right_chat_suppresses_duplicate_events_and_resets_only_that_route()
    {
        using var handler = new FixtureHttp(TelegramIdentity, Success, Success, Success, Success, Success);
        using var http = new HttpClient(handler);
        var adapter = new TelegramAdapter(Settings("telegram", "12,34"), http);
        await adapter.IdentifyAsync(Token);
        var conversations = new List<string>();
        var requests = new List<(string Session, string Text)>();
        Task<string> Start(IncomingMessage input, CancellationToken _)
        {
            conversations.Add(input.ScopeId);
            return Task.FromResult("session-" + conversations.Count);
        }
        Task<string> Reply(string session, IncomingMessage input, CancellationToken _)
        {
            requests.Add((session, input.Text));
            return Task.FromResult("ok");
        }
        using (var ledger = new MessageLedger(Database))
        {
            var pump = new MessagePump(ledger, adapter, Start, Reply);
            pump.Offer(Inbound("1"));
            pump.Offer(Inbound("1"));
            pump.Offer(Inbound("2") with { SenderId = "34", ChatId = "34" });
            pump.Offer(Inbound("3") with { SenderId = "99", ChatId = "99" });
            pump.Offer(Inbound("4") with { BotId = "other" });
            await pump.DrainAsync(Token);
        }

        using (var reopened = new MessageLedger(Database))
        {
            var pump = new MessagePump(reopened, adapter, Start, Reply);
            pump.Offer(Inbound("1"));
            pump.Offer(Inbound("5", "continue"));
            pump.Offer(Inbound("6", "/new"));
            pump.Offer(Inbound("7", "fresh"));
            await pump.DrainAsync(Token);
        }
        Assert.Equal(3, conversations.Count);
        Assert.Equal([("session-1", "hello"), ("session-2", "hello"), ("session-1", "continue"), ("session-3", "fresh")], requests);
        Assert.Equal("Started a new chat.", handler.Requests[4].Body.Text("text"));
        Assert.Equal(6, handler.Requests.Count);
    }

    [Fact]
    public async Task Recovery_replays_only_unstarted_work_and_safe_pending_deliveries()
    {
        using (var ledger = new MessageLedger(Database))
        {
            ledger.Enqueue(Inbound("1", "started"));
            Assert.NotNull(ledger.Take("telegram", "500"));
            ledger.Enqueue(Inbound("2", "sending"));
            ledger.Ready(ledger.Take("telegram", "500")!.Id, "uncertain");
            Assert.Equal("uncertain", ledger.Take("telegram", "500")!.Reply);
            ledger.Enqueue(Inbound("3", "response ready"));
            ledger.Ready(ledger.Take("telegram", "500")!.Id, "deliver once");
            ledger.Enqueue(Inbound("4", "queued"));
        }

        using var reopened = new MessageLedger(Database);
        Assert.Equal(2, reopened.Interrupted);
        Assert.False(reopened.Enqueue(Inbound("1")));
        Assert.False(reopened.Enqueue(Inbound("2")));
        using var handler = new FixtureHttp(TelegramIdentity, Success, Success);
        using var http = new HttpClient(handler);
        var adapter = new TelegramAdapter(Settings("telegram", "12"), http);
        await adapter.IdentifyAsync(Token);
        var pump = new MessagePump(reopened, adapter, (_, _) => Task.FromResult("session"),
            (_, m, _) => Task.FromResult("processed " + m.Text));
        await pump.DrainAsync(Token);
        Assert.Equal(["deliver once", "processed queued"], handler.Requests.Skip(1).Select(c => c.Body.Text("text")));
        Assert.Null(reopened.Take("telegram", "500"));
    }

    [Fact]
    public async Task Permission_is_rechecked_for_both_queued_prompts_and_replies()
    {
        using var db = new MessageLedger(Database);
        db.Enqueue(Inbound("1"));
        db.Ready(db.Take("telegram", "500")!.Id, "pending");
        db.Enqueue(Inbound("2"));
        using var handler = new FixtureHttp(TelegramIdentity);
        using var http = new HttpClient(handler);
        var adapter = new TelegramAdapter(Settings("telegram", "34"), http);
        await adapter.IdentifyAsync(Token);
        int calls = 0;
        var pump = new MessagePump(db, adapter, (_, _) => Task.FromResult((++calls).ToString()),
            (_, _, _) => Task.FromResult("forbidden"));
        await pump.DrainAsync(Token);
        Assert.Equal(0, calls);
        Assert.Single(handler.Requests);
        Assert.Null(db.Take("telegram", "500"));
    }

    [Fact]
    public async Task Turn_and_delivery_failures_never_echo_credentials_or_user_text_or_retry_paid_calls()
    {
        using var db = new MessageLedger(Database);
        using var handler = new FixtureHttp(TelegramIdentity, "timeout", Success);
        using var http = new HttpClient(handler);
        var adapter = new TelegramAdapter(Settings("telegram", "12"), http);
        await adapter.IdentifyAsync(Token);
        var logs = new List<string>();
        int calls = 0;
        var pump = new MessagePump(db, adapter, (_, _) => Task.FromResult("one"), (_, _, _) =>
        {
            calls++;
            throw new InvalidOperationException("private credential");
        }, logs.Add);
        pump.Offer(Inbound("1", "private prompt"));
        pump.Offer(Inbound("2", "another prompt"));
        await pump.DrainAsync(Token);
        pump.Offer(Inbound("1", "private prompt"));
        await pump.DrainAsync(Token);
        Assert.Equal(2, calls);
        Assert.Equal(3, handler.Requests.Count);
        Assert.DoesNotContain("private", handler.Requests[2].Body.Text("text")!);
        string log = string.Join("\n", logs);
        Assert.DoesNotContain("private", log);
        Assert.DoesNotContain("sensitive connection information", log);
        Assert.DoesNotContain("500:example", log);
    }

    [Fact]
    public void A_second_host_cannot_consume_the_same_journal()
    {
        using var owner = new MessageLedger(Database);
        Assert.Throws<IOException>(() => new MessageLedger(Database));
    }

    public void Dispose() => _home.Delete(true);
}
