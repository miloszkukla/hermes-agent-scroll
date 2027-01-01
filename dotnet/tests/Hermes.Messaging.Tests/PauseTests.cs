using Microsoft.Data.Sqlite;

namespace Hermes.Messaging.Tests;

public sealed partial class ChatControlTests
{
    [Fact]
    public async Task Operator_pause_preserves_an_active_turn_and_blocks_a_queued_prompt_and_a_reset()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        bool paused = false;
        int creates = 0, calls = 0;
        var started = Signal();
        var release = Signal();
        var pump = new MessagePump(ledger, await Bot(http), (_, _) => Task.FromResult("chat-" + ++creates),
            async (_, _, token) =>
            {
                calls++;
                started.TrySetResult();
                await release.Task.WaitAsync(Limit, token);
                return "already running";
            }, isPaused: () => paused);
        var original = Input("1", "active prompt");
        pump.Offer(original);
        var processing = pump.DrainAsync(Token);
        try
        {
            await started.Task.WaitAsync(Limit, Token);
            pump.Offer(Input("2", "queued before pause"));
            paused = true;
            pump.Offer(Input("3", "/reset"));
            pump.Offer(Input("4", "during pause"));
        }
        finally { release.TrySetResult(); }
        await processing.WaitAsync(Limit, Token);
        Assert.Equal("already running", (await transport.Next()).Text);
        for (int i = 0; i < 3; i++)
            Assert.Equal(MessagingHost.PausedReply, (await transport.Next()).Text);
        Assert.Equal("chat-1", ledger.GetRoute(original.ScopeId));
        Assert.Equal(1, calls);
        Assert.Equal(1, creates);
        paused = false;
        pump.Offer(Input("2", "queued before pause"));
        pump.Offer(Input("4", "during pause"));
        await pump.DrainAsync(Token);
        Assert.False(transport.HasMore);
        Assert.Equal(1, calls);
        pump.Offer(Input("5", "new request"));
        await pump.DrainAsync(Token);
        Assert.Equal(2, calls);
        Assert.Equal(1, creates);
    }

    [Fact]
    public async Task The_pause_decision_is_atomic_with_the_receipt_and_survives_restart()
    {
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var bot = await Bot(http);
        var blocked = Input("1", "sensitive request");
        using (var ledger = new MessageLedger(Database))
        {
            var pump = new MessagePump(ledger, bot, Start, (_, _, _) => throw new InvalidOperationException(),
                isPaused: () => throw new IOException("private operator detail"));
            pump.Offer(blocked);
            pump.Offer(blocked);
            pump.Offer(Input("2", "forbidden", sender: "99"));
        }
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT state,payload,reply FROM inbox";
            using var rows = command.ExecuteReader();
            Assert.True(rows.Read());
            Assert.Equal("ready", rows.GetString(0));
            Assert.DoesNotContain("sensitive", rows.GetString(1));
            Assert.Equal(MessagingHost.PausedReply, rows.GetString(2));
            Assert.False(rows.Read());
        }
        using var reopened = new MessageLedger(Database);
        int calls = 0;
        var resumed = new MessagePump(reopened, bot, Start, (_, _, _) => Task.FromResult("reply " + ++calls));
        resumed.Offer(blocked);
        await resumed.DrainAsync(Token);
        Assert.Equal(new Reply(-100, 7, MessagingHost.PausedReply), await transport.Next());
        Assert.False(transport.HasMore);
        Assert.Null(reopened.GetRoute(blocked.ScopeId));
        Assert.Equal(0, calls);
        Assert.Null(reopened.Take("telegram", "500"));
    }

    [Fact]
    public async Task A_paused_bot_answers_read_controls_without_changing_the_route_model_or_style()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var scope = Input("0", "seed").ScopeId;
        ledger.Bind(scope, "a", title: "First");
        ledger.Bind(scope, "b", title: "Second");
        var commands = new List<MessagingCommand>();
        var pump = new MessagePump(ledger, await Bot(http), (_, _) => throw new InvalidOperationException(),
            (_, _, _) => throw new InvalidOperationException(), usage: (_, _, _) => Task.FromResult(new MessagingUsage(4, 5)),
            control: (session, _, request, _) =>
            {
                Assert.Equal("b", session);
                commands.Add(request.Command);
                return Task.FromResult(new MessagingControlResult("local report"));
            }, isPaused: () => true);
        int eventId = 0;
        async Task<string> ReplyTo(string text)
        {
            pump.Offer(Input((++eventId).ToString(), text));
            await pump.DrainAsync(Token);
            return (await transport.Next()).Text;
        }
        foreach (var text in new[] { "new prompt", "/unpause", "/pause off", "/estop resume", "/new", "/new title",
                     "/undo", "/retry", "/compress", "/model reset", "/personality teacher", "/branch name", "/title changed",
                     "/resume First", "/resume 1" })
            Assert.Equal(MessagingHost.PausedReply, await ReplyTo(text));
        Assert.Empty(commands);
        Assert.Equal("b", ledger.GetRoute(scope));
        Assert.Null(ledger.GetModel(scope));
        Assert.Null(ledger.GetPersonality(scope));
        Assert.Contains("paused", await ReplyTo("/status"));
        Assert.Contains("/status", await ReplyTo("/help"));
        Assert.Contains("9 tokens", await ReplyTo("/usage"));
        Assert.Contains("Second", await ReplyTo("/title"));
        Assert.Contains("First", await ReplyTo("/resume"));
        Assert.Contains("Second", await ReplyTo("/resume search Sec"));
        Assert.Equal(ChatControl.Idle, await ReplyTo("/stop"));
        foreach (var text in new[] { "/model list", "/personality", "/context", "/insights", "/compress --preview" })
            Assert.Equal("local report", await ReplyTo(text));
        Assert.Equal([MessagingCommand.Model, MessagingCommand.Personality, MessagingCommand.Context,
            MessagingCommand.Insights, MessagingCommand.Compress], commands);
        Assert.Equal("b", ledger.GetRoute(scope));
        Assert.False(transport.HasMore);
    }

    [Fact]
    public async Task Pause_during_creation_does_not_bind_a_route_or_start_generation()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        bool paused = false;
        var pump = new MessagePump(ledger, await Bot(http), (_, _) =>
        {
            paused = true;
            return Task.FromResult("unselected");
        }, (_, _, _) => throw new InvalidOperationException(), isPaused: () => paused);
        var input = Input("1", "incoming");
        pump.Offer(input);
        await pump.DrainAsync(Token);
        Assert.Equal(MessagingHost.PausedReply, (await transport.Next()).Text);
        Assert.Null(ledger.GetRoute(input.ScopeId));
    }
}
