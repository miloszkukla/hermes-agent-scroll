using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using static Hermes.Messaging.Tests.Fixture;

namespace Hermes.Messaging.Tests;

public sealed partial class ChatControlTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-messaging-controls-");
    private string Database => Path.Combine(_home.FullName, "messaging.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    private static IncomingMessage Input(string id, string text, string sender = "12", string chat = "-100",
        string thread = "7", string bot = "500") => new("telegram", bot, sender, chat, thread, id, text, false, true);

    private static async Task<TelegramAdapter> Bot(HttpClient http)
    {
        var adapter = new TelegramAdapter(Settings("telegram", "12,34", "-100,-101"), http);
        await adapter.IdentifyAsync(Token);
        return adapter;
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Task<string> Start(IncomingMessage input, CancellationToken _) => Task.FromResult("chat-" + input.ScopeId);

    [Fact]
    public async Task Stop_only_interrupts_the_matching_bot_sender_chat_and_thread_and_never_its_replacement()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        using var otherTransport = new Capture(501);
        using var otherHttp = new HttpClient(otherTransport);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var started = Signal();
        var cancelled = Signal();
        var release = Signal();
        var nextStarted = Signal();
        var nextCancelled = Signal();
        var nextRelease = Signal();
        var calls = new ConcurrentQueue<(string, string)>();
        async Task<string> Respond(string id, IncomingMessage input, CancellationToken token)
        {
            calls.Enqueue((id, input.Text));
            if (input.Text == "first")
            {
                using var callback = token.Register(() => cancelled.TrySetResult());
                started.TrySetResult();
                // Simulate a provider returning a stale answer despite cancellation.
                await release.Task.WaitAsync(Limit, Token);
                return "stale";
            }
            if (input.Text == "replacement")
            {
                using var callback = token.Register(() => nextCancelled.TrySetResult());
                nextStarted.TrySetResult();
                await nextRelease.Task.WaitAsync(Limit, Token);
                return "new answer";
            }
            return "unexpected queued response";
        }
        var pump = new MessagePump(ledger, await Bot(http), Start, Respond);
        var other = new MessagePump(ledger, await Bot(otherHttp), Start, Respond);
        var run = pump.RunAsync(stop.Token);
        var first = Input("1", "first");
        try
        {
            pump.Offer(first);
            await started.Task.WaitAsync(Limit, Token);
            pump.Offer(Input("2", "queued"));
            pump.Offer(Input("3", "/stop", sender: "99"));
            pump.Offer(Input("4", "/stop") with { Mentioned = false });
            pump.Offer(Input("5", "/stop", thread: "8"));
            Assert.Equal(new Reply(-100, 8, ChatControl.Idle), await transport.Next());
            pump.Offer(Input("6", "/stop", chat: "-101"));
            Assert.Equal(new Reply(-101, 7, ChatControl.Idle), await transport.Next());
            pump.Offer(Input("7", "/stop", sender: "34"));
            Assert.Equal(ChatControl.Idle, (await transport.Next()).Text);
            other.Offer(Input("8", "/stop", bot: "501"));
            await other.DrainAsync(Token);
            Assert.Equal(ChatControl.Idle, (await otherTransport.Next()).Text);
            Assert.False(cancelled.Task.IsCompleted);

            var interrupt = Input("9", "!cancel");
            pump.Offer(interrupt);
            await cancelled.Task.WaitAsync(Limit, Token);
            Assert.Equal(new Reply(-100, 7, ChatControl.Stopped), await transport.Next());
            pump.Offer(Input("10", "replacement"));
            Assert.False(nextStarted.Task.IsCompleted);
            release.TrySetResult();
            await nextStarted.Task.WaitAsync(Limit, Token);
            pump.Offer(interrupt);
            Assert.False(nextCancelled.Task.IsCompleted);
            nextRelease.TrySetResult();
            Assert.Equal(new Reply(-100, 7, "new answer"), await transport.Next());
        }
        finally
        {
            release.TrySetResult();
            nextRelease.TrySetResult();
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
        Assert.Equal([("chat-" + first.ScopeId, "first"), ("chat-" + first.ScopeId, "replacement")], calls.ToArray());
        Assert.Equal("chat-" + first.ScopeId, ledger.GetRoute(first.ScopeId));
        Assert.False(transport.HasMore);
        Assert.Null(ledger.Take("telegram", "500"));
    }

    [Fact]
    public async Task Separate_routes_make_progress_while_same_route_followups_stay_in_order()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var release = Signal();
        var started = Signal();
        var calls = new ConcurrentQueue<string>();
        var pump = new MessagePump(ledger, await Bot(http), Start, async (_, message, token) =>
        {
            calls.Enqueue(message.Text);
            if (message.Text == "slow")
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return "answer " + message.Text;
        });
        var run = pump.RunAsync(shutdown.Token);
        try
        {
            pump.Offer(Input("11", "slow"));
            await started.Task.WaitAsync(Limit, Token);
            pump.Offer(Input("12", "same chat"));
            pump.Offer(Input("13", "another sender", sender: "34"));
            pump.Offer(Input("14", "another thread", thread: "10"));
            var independent = new[] { await transport.Next(), await transport.Next() };
            Assert.Contains(new Reply(-100, 7, "answer another sender"), independent);
            Assert.Contains(new Reply(-100, 10, "answer another thread"), independent);
            Assert.DoesNotContain("same chat", calls);
            release.TrySetResult();
            Assert.Equal("answer slow", (await transport.Next()).Text);
            Assert.Equal("answer same chat", (await transport.Next()).Text);
        }
        finally
        {
            await shutdown.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
    }

    [Fact]
    public async Task Stop_between_response_chunks_suppresses_the_remainder_and_preserves_chat_history()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var pump = new MessagePump(ledger, await Bot(http), Start, (_, _, _) => Task.FromResult(new string('a', 5000)));
        var ask = Input("15", "long answer");
        pump.Offer(ask);
        var drain = pump.DrainAsync(Token);
        Assert.Equal(4096, (await transport.Next()).Text.Length);
        pump.Offer(Input("16", "/stop"));
        await drain.WaitAsync(Limit, Token);
        Assert.Equal(ChatControl.Stopped, (await transport.Next()).Text);
        Assert.False(transport.HasMore);
        Assert.Equal("chat-" + ask.ScopeId, ledger.GetRoute(ask.ScopeId));
    }

    [Fact]
    public async Task Stop_withdraws_pending_prompts_and_ready_replies_in_a_pre_upgrade_journal_across_restart()
    {
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var adapter = await Bot(http);
        var ask = Input("20", "prepared");
        using (var original = new MessageLedger(Database))
        {
            original.Bind(ask.ScopeId, "retained-session");
            original.Enqueue(ask);
            original.Ready(original.Take("telegram", "500")!.Id, "never resend");
            original.Enqueue(Input("21", "never ask"));
            original.Enqueue(Input("22", "/status", thread: "9"));
        }

        // Recreate the original schema without the new scheduling column.
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "DROP INDEX active_routes; ALTER TABLE inbox DROP COLUMN lane;";
            command.ExecuteNonQuery();
        }

        var interrupt = Input("23", "/stop");
        using (var pending = new MessageLedger(Database))
        {
            var pump = new MessagePump(pending, adapter, Start, (_, _, _) => throw new InvalidOperationException());
            pump.Offer(interrupt);
        }
        using var resumed = new MessageLedger(Database);
        var next = new MessagePump(resumed, adapter, Start, (session, _, _) => Task.FromResult(session));
        next.Offer(Input("24", "still here"));
        next.Offer(interrupt);
        await next.DrainAsync(Token);
        Assert.Equal(9, (await transport.Next()).Thread);
        Assert.Equal(ChatControl.Stopped, (await transport.Next()).Text);
        Assert.Equal("retained-session", (await transport.Next()).Text);
        Assert.False(transport.HasMore);
    }

    [Fact]
    public async Task Usage_is_scoped_to_the_current_session_and_controls_do_not_call_the_model()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        int charged = 0;
        var queries = new List<(string, string)>();
        var pump = new MessagePump(ledger, await Bot(http), Start,
            (_, _, _) => Task.FromResult((++charged).ToString()), usage: (session, input, _) =>
            {
                queries.Add((session, input.ScopeId));
                return Task.FromResult(new MessagingUsage(1000, 100, 200, 3));
            });
        var inbound = Input("30", "!USAGE");
        ledger.Bind(inbound.ScopeId, "only-this-session");
        pump.Offer(inbound);
        pump.Offer(Input("31", "/usage", sender: "34"));
        pump.Offer(Input("32", "/usage", thread: "9"));
        pump.Offer(Input("33", "/usage reset --force"));
        pump.Offer(Input("34", "/stop all"));
        pump.Offer(Input("35", "/help 1"));
        pump.Offer(Input("36", "!commands"));
        await pump.DrainAsync(Token);
        var usage = (await transport.Next()).Text;
        Assert.Contains("1,100 tokens", usage);
        Assert.Contains("Input 1,000", usage);
        Assert.Contains("Output 100", usage);
        Assert.Contains("Cached input 200", usage);
        Assert.Contains("Model requests 3", usage);
        Assert.DoesNotContain("only-this-session", usage);
        Assert.Contains("No usage", (await transport.Next()).Text);
        Assert.Contains("No usage", (await transport.Next()).Text);
        Assert.Contains("by itself", (await transport.Next()).Text);
        Assert.Contains("by itself", (await transport.Next()).Text);
        var help = (await transport.Next()).Text;
        Assert.Contains("/stop", help);
        Assert.Contains("/usage", help);
        Assert.Contains("/new", help);
        Assert.Equal(help, (await transport.Next()).Text);
        Assert.Equal([("only-this-session", inbound.ScopeId)], queries);
        Assert.Equal(0, charged);
        Assert.Null(ledger.GetRoute(Input("31", "/usage", sender: "34").ScopeId));
    }

    [Fact]
    public async Task Failed_usage_read_returns_no_private_data_and_never_falls_through_to_an_agent()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var query = Input("40", "/usage");
        ledger.Bind(query.ScopeId, "private-session");
        var pump = new MessagePump(ledger, await Bot(http), Start,
            (_, _, _) => Task.FromResult("must not reach model"),
            usage: (_, _, _) => throw new InvalidOperationException("private account details"));
        pump.Offer(query);
        await pump.DrainAsync(Token);
        Assert.Equal("Usage is unavailable for this chat.", (await transport.Next()).Text);
    }

    [Fact]
    public async Task Shutdown_during_an_uncooperative_model_never_persists_a_late_answer_as_ready()
    {
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using (var ledger = new MessageLedger(Database))
        {
            var pump = new MessagePump(ledger, await Bot(http), Start, async (_, _, _) =>
            {
                await shutdown.CancelAsync();
                return "late model output";
            });
            pump.Offer(Input("50", "hello"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pump.DrainAsync(shutdown.Token));
        }
        using var reopened = new MessageLedger(Database);
        Assert.Equal(1, reopened.Interrupted);
        Assert.Null(reopened.Take("telegram", "500"));
        Assert.False(transport.HasMore);
    }

    private sealed record Reply(long Chat, long Thread, string Text);

    private sealed class Capture(long account = 500) : HttpMessageHandler
    {
        private readonly Channel<Reply> _sent = Channel.CreateUnbounded<Reply>();
        internal bool HasMore => _sent.Reader.TryPeek(out _);
        internal Task<Reply> Next() => _sent.Reader.ReadAsync(Token).AsTask().WaitAsync(Limit, Token);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("getMe", StringComparison.Ordinal))
                return BridgeFixtures.Json(new { ok = true, result = new { id = account, is_bot = true, username = "ExampleBot" } });
            var body = JsonElement.Parse(await request.Content!.ReadAsStringAsync(token));
            _sent.Writer.TryWrite(new Reply(body.Number("chat_id")!.Value, body.Number("message_thread_id")!.Value, body.Text("text")!));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Success) };
        }
    }

    public void Dispose() => _home.Delete(true);
}
