using Microsoft.Data.Sqlite;

namespace Hermes.Messaging.Tests;

public sealed partial class ChatControlTests
{
    [Theory]
    [InlineData("/context", MessagingCommand.Context, "")]
    [InlineData(" !CTX ALL ", MessagingCommand.Context, "all")]
    [InlineData("/context full", MessagingCommand.Context, "full")]
    [InlineData("!context details", MessagingCommand.Context, "details")]
    [InlineData("/personality", MessagingCommand.Personality, "")]
    [InlineData("!personality Teacher", MessagingCommand.Personality, "teacher")]
    [InlineData("/undo", MessagingCommand.Undo, "")]
    [InlineData("!undo 3", MessagingCommand.Undo, "3")]
    [InlineData("!retry", MessagingCommand.Retry, "")]
    public void Text_controls_parse_only_their_own_arguments(string text, MessagingCommand kind, string argument)
    {
        Assert.Equal(ChatControl.Control, ChatControl.Read(Input("1", text), out var request));
        Assert.Equal(new MessagingControl(kind, argument), request);
    }

    [Theory]
    [InlineData("!context another-chat")]
    [InlineData("!personality ../guide")]
    [InlineData("!personality creative\nretry")]
    [InlineData("/undo 0")]
    [InlineData("/undo -2")]
    [InlineData("/undo 3 more")]
    [InlineData("/undo 999999999999")]
    [InlineData("!retry all")]
    [InlineData("/retry\nmessage")]
    public void Malformed_controls_are_never_model_prompts(string text)
    {
        Assert.Equal(ChatControl.Invalid, ChatControl.Read(Input("1", text), out var request));
        Assert.Null(request);
    }

    [Fact]
    public async Task Styles_are_durable_and_isolated_even_before_a_session_exists_and_after_reset()
    {
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var bot = await Bot(http);
        var style = Input("100", "/personality concise");
        int selected = 0;
        var seen = new List<(string, string?)>();
        Task<string> Respond(string id, IncomingMessage input, CancellationToken _)
        {
            seen.Add((input.Text, input.Personality));
            return Task.FromResult(input.Personality ?? "default");
        }
        Task<MessagingControlResult> Choose(string? session, IncomingMessage input, MessagingControl request, CancellationToken _)
        {
            selected++;
            return Task.FromResult(new MessagingControlResult("style selected", Personality: request.Argument));
        }
        using (var ledger = new MessageLedger(Database))
        {
            var pump = new MessagePump(ledger, bot, Start, Respond, control: Choose);
            pump.Offer(style);
            pump.Offer(style with { SenderId = "999", EventId = "101" });
            pump.Offer(style with { Mentioned = false, EventId = "102" });
            await pump.DrainAsync(Token);
            Assert.Equal("style selected", (await transport.Next()).Text);
            Assert.Null(ledger.GetRoute(style.ScopeId));
        }
        using var reopened = new MessageLedger(Database);
        var resumed = new MessagePump(reopened, bot, Start, Respond, control: Choose);
        resumed.Offer(style);
        resumed.Offer(Input("103", "first"));
        resumed.Offer(Input("104", "sender", sender: "34"));
        resumed.Offer(Input("105", "thread", thread: "8"));
        resumed.Offer(Input("106", "chat", chat: "-101"));
        resumed.Offer(Input("107", "/new"));
        resumed.Offer(Input("108", "fresh"));
        resumed.Offer(Input("109", "/personality none"));
        resumed.Offer(Input("110", "cleared") with { Personality = "teacher" });
        await resumed.DrainAsync(Token);
        Assert.Equal(2, selected);
        Assert.Equal([("first", "concise"), ("sender", null), ("thread", null), ("chat", null),
            ("fresh", "concise"), ("cleared", "none")], seen);
        Assert.Null(reopened.GetPersonality((style with { BotId = "501" }).ScopeId));
    }

    [Fact]
    public async Task Retry_and_undo_select_their_branch_before_the_next_message_and_ignore_duplicate_receipts()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var commands = new List<(string?, MessagingCommand, string)>();
        var prompts = new List<(string, string)>();
        var pump = new MessagePump(ledger, await Bot(http), Start,
            (session, input, _) =>
            {
                prompts.Add((session, input.Text));
                return Task.FromResult("answered");
            }, control: (session, _, control, _) =>
            {
                commands.Add((session, control.Command, control.Argument));
                return Task.FromResult(control.Command switch
                {
                    MessagingCommand.Retry => new MessagingControlResult("retry answer", "after-retry"),
                    MessagingCommand.Undo => new MessagingControlResult("reverted", "after-undo"),
                    _ => new MessagingControlResult("estimated context")
                });
            });
        var retry = Input("120", "/retry");
        ledger.Bind(retry.ScopeId, "source");
        pump.Offer(retry);
        pump.Offer(Input("121", "after retry"));
        pump.Offer(Input("122", "/undo 2"));
        pump.Offer(Input("123", "!ctx all"));
        pump.Offer(Input("124", "after undo"));
        pump.Offer(retry);
        await pump.DrainAsync(Token);
        Assert.Equal([("source", MessagingCommand.Retry, ""), ("after-retry", MessagingCommand.Undo, "2"),
            ("after-undo", MessagingCommand.Context, "all")], commands);
        Assert.Equal([("after-retry", "after retry"), ("after-undo", "after undo")], prompts);
        Assert.Equal("after-undo", ledger.GetRoute(retry.ScopeId));
        Assert.Equal("retry answer", (await transport.Next()).Text);
        Assert.Equal("answered", (await transport.Next()).Text);
        Assert.Equal("reverted", (await transport.Next()).Text);
        Assert.Equal("estimated context", (await transport.Next()).Text);
        Assert.Equal("answered", (await transport.Next()).Text);
        Assert.False(transport.HasMore);
    }

    [Fact]
    public async Task Restart_delivers_a_saved_retry_once_and_next_turn_uses_the_same_branch()
    {
        var retry = Input("125", "/retry");
        using (var original = new MessageLedger(Database))
        {
            original.Bind(retry.ScopeId, "source");
            original.Enqueue(retry);
            original.Ready(original.Take("telegram", "500")!.Id, "completed answer", "branch");
        }
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var pump = new MessagePump(ledger, await Bot(http), Start, (session, _, _) => Task.FromResult(session),
            control: (_, _, _, _) => throw new InvalidOperationException("The retry was already handled."));
        pump.Offer(retry);
        pump.Offer(Input("126", "next"));
        await pump.DrainAsync(Token);
        Assert.Equal("completed answer", (await transport.Next()).Text);
        Assert.Equal("branch", (await transport.Next()).Text);
        Assert.False(transport.HasMore);
    }

    [Fact]
    public void Failed_branch_commit_also_rolls_back_the_pending_reply()
    {
        var retry = Input("127", "/retry");
        using (var journal = new MessageLedger(Database))
        {
            journal.Bind(retry.ScopeId, "source");
            journal.Enqueue(retry);
            long id = journal.Take("telegram", "500")!.Id;
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
            db.Open();
            using var block = db.CreateCommand();
            block.CommandText = "CREATE TRIGGER reject_update BEFORE UPDATE ON routes BEGIN SELECT RAISE(ABORT, 'fixture'); END;";
            block.ExecuteNonQuery();
            Assert.Throws<SqliteException>(() => journal.Ready(id, "never send", "branch"));
        }
        using var reopened = new MessageLedger(Database);
        Assert.Equal("source", reopened.GetRoute(retry.ScopeId));
        Assert.Equal(1, reopened.Interrupted);
        Assert.Null(reopened.Take("telegram", "500"));
    }

    [Fact]
    public async Task Stop_during_retry_suppresses_the_answer_and_keeps_the_original_session()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var entered = Signal();
        var release = Signal();
        var retry = Input("130", "!retry");
        ledger.Bind(retry.ScopeId, "original");
        var pump = new MessagePump(ledger, await Bot(http), Start, (session, _, _) => Task.FromResult(session),
            control: async (_, _, _, _) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(Token);
                return new MessagingControlResult("late answer", "abandoned-branch");
            });
        pump.Offer(retry);
        var active = pump.DrainAsync(Token);
        await entered.Task.WaitAsync(Limit, Token);
        pump.Offer(Input("131", "!stop"));
        pump.Offer(Input("132", "next"));
        release.TrySetResult();
        await active.WaitAsync(Limit, Token);
        Assert.Equal(ChatControl.Stopped, (await transport.Next()).Text);
        Assert.Equal("original", (await transport.Next()).Text);
        Assert.Equal("original", ledger.GetRoute(retry.ScopeId));
        Assert.False(transport.HasMore);
    }

    [Fact]
    public void A_stopped_journal_row_cannot_switch_conversations_or_change_personality()
    {
        using var ledger = new MessageLedger(Database);
        var retry = Input("140", "/retry");
        ledger.Bind(retry.ScopeId, "original");
        ledger.Enqueue(retry);
        var row = ledger.Take("telegram", "500")!;
        ledger.Enqueue(Input("141", "/stop"));
        ledger.Ready(row.Id, "stale", "branch", "concise");
        Assert.Equal("original", ledger.GetRoute(retry.ScopeId));
        Assert.Null(ledger.GetPersonality(retry.ScopeId));
        Assert.Equal(ChatControl.Stopped, ledger.Take("telegram", "500")!.Reply);
        Assert.Null(ledger.Take("telegram", "500"));
    }

    [Fact]
    public async Task A_failed_control_has_no_side_effects_and_never_uses_the_model_as_fallback()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var adapter = await Bot(http);
        int charged = 0;
        Task<string> Respond(string _, IncomingMessage input, CancellationToken token) => Task.FromResult((++charged).ToString());
        var pump = new MessagePump(ledger, adapter, Start, Respond,
            control: (_, _, _, _) => throw new InvalidOperationException("private provider details"));
        var query = Input("150", "/retry");
        ledger.Bind(query.ScopeId, "original");
        pump.Offer(query);
        pump.Offer(Input("151", "/retry --all"));
        await pump.DrainAsync(Token);
        var unavailable = new MessagePump(ledger, adapter, Start, Respond);
        unavailable.Offer(Input("152", "!personality teacher"));
        await unavailable.DrainAsync(Token);
        Assert.DoesNotContain("private", (await transport.Next()).Text);
        Assert.Contains("by itself", (await transport.Next()).Text);
        Assert.Contains("unavailable", (await transport.Next()).Text);
        Assert.Equal("original", ledger.GetRoute(query.ScopeId));
        Assert.Equal(0, charged);
    }
}
