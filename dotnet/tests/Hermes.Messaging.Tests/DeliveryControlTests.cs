using Microsoft.Data.Sqlite;

namespace Hermes.Messaging.Tests;

public sealed partial class ChatControlTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddDays(1);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Start_is_a_silent_receipt_and_whoami_describes_only_the_authorized_sender()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var pump = new MessagePump(ledger, await Bot(http), Start, (_, _, _) => throw new InvalidOperationException());
        var ping = Input("1", "/start private-launch-payload");
        pump.Offer(ping);
        pump.Offer(ping with { Text = "not a new event" });
        pump.Offer(Input("2", "!START"));
        pump.Offer(Input("3", "/whoami", sender: "99"));
        pump.Offer(Input("4", "/whoami") with { Mentioned = false });
        pump.Offer(Input("5", "/whoami"));
        pump.Offer(Input("6", "!whoami", chat: "12") with { Direct = true, Mentioned = false });
        await pump.DrainAsync(Token);
        string group = (await transport.Next()).Text;
        Assert.Contains("telegram · shared room · thread", group);
        Assert.Contains("Sender ID hidden", group);
        Assert.Contains("/mute", group);
        Assert.DoesNotContain("/retry", group);
        Assert.DoesNotContain("12", group);
        Assert.DoesNotContain("-100", group);
        string direct = (await transport.Next()).Text;
        Assert.Contains("direct message", direct);
        Assert.Contains("Sender ID · 12", direct);
        Assert.False(transport.HasMore);
        Assert.Null(ledger.GetRoute(ping.ScopeId));
        CheckSilentRows("start", 2);
    }

    [Fact]
    public async Task Mute_and_start_leave_an_active_turn_and_previously_admitted_followups_alone()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var entered = Signal();
        var release = Signal();
        var calls = new List<string>();
        var pump = new MessagePump(ledger, await Bot(http), Start, async (_, message, token) =>
        {
            calls.Add(message.Text);
            entered.TrySetResult();
            await release.Task.WaitAsync(Limit, token);
            return message.Text;
        });
        pump.Offer(Input("1", "active"));
        var drain = pump.DrainAsync(Token);
        await entered.Task.WaitAsync(Limit, Token);
        try
        {
            pump.Offer(Input("2", "/start"));
            pump.Offer(Input("3", "accepted before mute"));
            pump.Offer(Input("4", "/mute"));
            pump.Offer(Input("5", "silenced"));
            pump.Offer(Input("6", "/unmute"));
            pump.Offer(Input("7", "accepted after unmute"));
        }
        finally { release.TrySetResult(); }
        await drain.WaitAsync(Limit, Token);
        Assert.Equal(["active", "accepted before mute", "accepted after unmute"], calls);
        Assert.Equal("active", (await transport.Next()).Text);
        Assert.Equal("accepted before mute", (await transport.Next()).Text);
        Assert.StartsWith("Muted", (await transport.Next()).Text);
        Assert.StartsWith("Unmuted", (await transport.Next()).Text);
        Assert.Equal("accepted after unmute", (await transport.Next()).Text);
        Assert.False(transport.HasMore);
    }

    [Fact]
    public async Task Mute_journals_one_toggle_and_blocks_only_this_sender_bot_chat_and_thread_across_restart()
    {
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        using var otherTransport = new Capture(501);
        using var otherHttp = new HttpClient(otherTransport);
        var bot = await Bot(http);
        var toggle = Input("1", "/mute");
        var hidden = Input("2", "sensitive body");
        var calls = new List<string>();
        Task<string> Echo(string id, IncomingMessage message, CancellationToken token)
        {
            calls.Add(message.Text);
            return Task.FromResult(message.Text);
        }
        using (var ledger = new MessageLedger(Database))
        {
            var pump = new MessagePump(ledger, bot, Start, Echo);
            pump.Offer(toggle with { Mentioned = false });
            pump.Offer(toggle);
            pump.Offer(toggle);
            pump.Offer(hidden);
        }
        CheckSilentRows("muted", 1);
        using var reopened = new MessageLedger(Database);
        var resumed = new MessagePump(reopened, bot, Start, Echo);
        resumed.Offer(toggle);
        resumed.Offer(Input("3", "/unknown"));
        resumed.Offer(Input("4", "other sender", sender: "34"));
        resumed.Offer(Input("5", "other thread", thread: "8"));
        resumed.Offer(Input("6", "other room", chat: "-101"));
        var other = new MessagePump(reopened, await Bot(otherHttp), Start, Echo);
        other.Offer(Input("1", "other bot", bot: "501"));
        await other.DrainAsync(Token);
        await resumed.DrainAsync(Token);
        Assert.Null(reopened.GetRoute(toggle.ScopeId));
        Assert.StartsWith("Muted", (await transport.Next()).Text);
        Assert.Equal("other sender", (await transport.Next()).Text);
        Assert.Equal("other thread", (await transport.Next()).Text);
        Assert.Equal("other room", (await transport.Next()).Text);
        Assert.Equal("other bot", (await otherTransport.Next()).Text);
        resumed.Offer(Input("7", "!mute off"));
        resumed.Offer(hidden);
        resumed.Offer(Input("8", "after unmute"));
        await resumed.DrainAsync(Token);
        Assert.StartsWith("Unmuted", (await transport.Next()).Text);
        Assert.Equal("after unmute", (await transport.Next()).Text);
        Assert.False(transport.HasMore);
        Assert.Equal(["other bot", "other sender", "other thread", "other room", "after unmute"], calls);
        CheckSilentRows("muted", 2);
    }

    private void CheckSilentRows(string state, int expected)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var read = db.CreateCommand();
        read.CommandText = """
            SELECT COUNT(*) FROM inbox WHERE state=$state AND receipt IS NOT NULL
            AND lane IS NULL AND payload IS NULL AND reply IS NULL
            """;
        read.Parameters.AddWithValue("$state", state);
        Assert.Equal((long)expected, read.ExecuteScalar());
    }

    [Fact]
    public async Task An_uncertain_acknowledgement_is_never_replayed_and_does_not_undo_the_mute()
    {
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var bot = await Bot(http);
        var toggle = Input("1", "/mute");
        using (var ledger = new MessageLedger(Database))
        {
            Assert.True(ledger.Enqueue(toggle));
            Assert.StartsWith("Muted", ledger.Take("telegram", "500")!.Reply);
            // The process stops after claiming the outbound send and before confirming it.
        }
        using var reopened = new MessageLedger(Database);
        Assert.Equal(1, reopened.Interrupted);
        var resumed = new MessagePump(reopened, bot, Start, (_, _, _) => throw new InvalidOperationException());
        resumed.Offer(toggle);
        resumed.Offer(Input("2", "should still be muted"));
        resumed.Offer(Input("3", "/mute status"));
        bot.Settings.Users.Remove("12");
        await resumed.DrainAsync(Token);
        Assert.False(transport.HasMore);
        bot.Settings.Users.Add("12");
        resumed.Offer(Input("4", "/mute status"));
        await resumed.DrainAsync(Token);
        Assert.StartsWith("Muted", (await transport.Next()).Text);
        Assert.False(transport.HasMore);
        Assert.Null(reopened.GetRoute(toggle.ScopeId));
        CheckSilentRows("muted", 1);
    }

    [Theory]
    [InlineData("/mute", "Muted")]
    [InlineData("/footer", "Reply footer is on")]
    public void A_failed_preference_write_rolls_back_the_receipt_and_acknowledgement(string command, string expected)
    {
        using var ledger = new MessageLedger(Database);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = """
            CREATE TRIGGER reject_preference BEFORE INSERT ON delivery_preferences
            BEGIN SELECT RAISE(FAIL, 'fixture failed the write'); END
            """;
        sql.ExecuteNonQuery();
        var toggle = Input("1", command);
        Assert.Throws<SqliteException>(() => ledger.Enqueue(toggle));
        Assert.Null(ledger.Take("telegram", "500"));
        sql.CommandText = "DROP TRIGGER reject_preference";
        sql.ExecuteNonQuery();
        Assert.True(ledger.Enqueue(toggle));
        Assert.False(ledger.Enqueue(toggle));
        Assert.StartsWith(expected, ledger.Take("telegram", "500")!.Reply);
        Assert.Null(ledger.Take("telegram", "500"));
    }

    [Fact]
    public async Task Timed_mute_replaces_an_indefinite_mute_and_expires_at_admission_without_replaying_messages()
    {
        var clock = new Clock();
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var bot = await Bot(http);
        var muted = Input("4", "too early");
        using (var ledger = new MessageLedger(Database, clock))
        {
            var pump = new MessagePump(ledger, bot, Start, (_, message, _) => Task.FromResult(message.Text));
            pump.Offer(Input("1", "/mute on"));
            pump.Offer(Input("2", "/mute 2 MINS"));
            pump.Offer(Input("3", "/mute 0"));
            clock.Now = clock.Now.AddMinutes(2).AddMilliseconds(-1);
            pump.Offer(muted);
        }
        clock.Now = clock.Now.AddMilliseconds(1);
        using var reopened = new MessageLedger(Database, clock);
        var resumed = new MessagePump(reopened, bot, Start, (_, message, _) => Task.FromResult(message.Text));
        resumed.Offer(muted);
        resumed.Offer(Input("5", "/mute status"));
        resumed.Offer(Input("6", "at expiry"));
        await resumed.DrainAsync(Token);
        Assert.StartsWith("Muted", (await transport.Next()).Text);
        Assert.Contains("2m", (await transport.Next()).Text);
        Assert.StartsWith("Use /mute", (await transport.Next()).Text);
        Assert.Contains("not muted", (await transport.Next()).Text);
        Assert.Equal("at expiry", (await transport.Next()).Text);
        Assert.False(transport.HasMore);
    }

    [Theory]
    [InlineData("30", 30)]
    [InlineData("1hour", 60)]
    [InlineData("2 hrs", 120)]
    [InlineData("3d", 4320)]
    [InlineData("1 day", 1440)]
    public void Mute_accepts_main_duration_forms(string input, int minutes)
    {
        var state = default(DeliveryPreferences).Decide(ChatControl.Mute, input, 1000).State;
        Assert.Equal(1000L + 60_000L * minutes, state.MutedUntil);
        Assert.False(state.Decide(ChatControl.Mute, "", 1000).State.Muted);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("2s")]
    [InlineData("1h now")]
    [InlineData("999999999999999999d")]
    [InlineData("9223372036854775808")]
    public void Invalid_mute_durations_do_not_clear_a_live_mute(string input)
    {
        var old = new DeliveryPreferences(10000, true);
        var result = old.Decide(ChatControl.Mute, input, 1000);
        Assert.StartsWith("Use /mute", result.Reply);
        Assert.Equal(old, result.State);
    }
}
