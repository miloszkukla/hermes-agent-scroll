using Microsoft.Data.Sqlite;

namespace Hermes.Messaging.Tests;

public sealed partial class TransferTests
{
    private static MessageLedger.Work Take(MessageLedger ledger) =>
        Assert.IsType<MessageLedger.Work>(ledger.Take("telegram", "500"));

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private void AssertScrubbed(string outcome)
    {
        using var db = Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT state,lane,payload,reply FROM inbox ORDER BY id DESC LIMIT 1";
        using var row = query.ExecuteReader();
        Assert.True(row.Read());
        Assert.Equal(outcome, row.GetString(0));
        Assert.True(row.IsDBNull(1));
        Assert.True(row.IsDBNull(2));
        Assert.True(row.IsDBNull(3));
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("running")]
    [InlineData("sending")]
    [InlineData("ready")]
    public async Task InterruptedTransferNeverRestartsOrResends(string state)
    {
        var bot = await Bot();
        var input = Input(bot, 1, "/handoff pull", 5);
        string nonce;
        using (var ledger = new MessageLedger(Database))
        {
            nonce = ledger.JournalId;
            Assert.True(ledger.Enqueue(input, pauseReply: state == "ready" ? MessagingHost.PausedReply : null));
            if (state is "running" or "sending")
            {
                var work = Take(ledger);
                Assert.True(ledger.TransferCurrent(work));
                if (state == "sending") Assert.True(ledger.BeginTransferSend(work));
            }
        }
        using (var reopened = new MessageLedger(Database))
        {
            Assert.Equal(nonce, reopened.JournalId);
            Assert.Equal(1, reopened.Interrupted);
            Assert.False(reopened.Enqueue(input));
            Assert.Null(reopened.Take("telegram", "500"));
            Assert.Null(reopened.GetRoute(input.ScopeId));
        }
        AssertScrubbed("interrupted");
        File.Delete(Database);
        using var replacement = new MessageLedger(Database);
        Assert.True(MessagingTransfer.ValidId(replacement.JournalId));
        Assert.NotEqual(nonce, replacement.JournalId);
    }

    [Fact]
    public async Task PublicationAndSelectionAreAtomicAndAcknowledgmentIsNotReplayedAfterCrash()
    {
        var bot = await Bot();
        var input = Input(bot, 2, Accept, 5);
        string scope = input.ScopeId;
        using (var ledger = new MessageLedger(Database))
        {
            Assert.True(ledger.Enqueue(Input(bot, 1, "hello", 5)));
            ledger.Ready(Take(ledger).Id, "OK", Prior, "concise", new("local", "hash"));
            ledger.Finish(Take(ledger).Id, "sent");
            Assert.True(ledger.Enqueue(input));
            var work = Take(ledger);
            Assert.Equal(1, work.TransferRevision);
            ledger.Ready(work.Id, "cannot bypass", Session);
            Assert.Equal(Prior, ledger.GetRoute(scope));
            Assert.False(ledger.BeginTransferSend(work, Operation, Session, () => false));
            Assert.True(ledger.TransferCurrent(work));
            Assert.Null(ledger.PublishedSession(scope, Operation));
            Assert.Equal(Prior, ledger.GetRoute(scope));
            Assert.Equal("concise", ledger.GetPersonality(scope));
            Assert.Equal("local", ledger.GetModel(scope)?.Alias);
            Assert.False(ledger.BeginTransferSend(work, Operation, Prior));
            Assert.True(ledger.BeginTransferSend(work, Operation, Session));
            Assert.False(ledger.TransferCurrent(work));
            Assert.True(ledger.TransferCurrent(work, sending: true, published: true));
        }

        using var reopened = new MessageLedger(Database);
        Assert.Equal(1, reopened.Interrupted);
        Assert.Equal(Session, reopened.PublishedSession(scope, Operation));
        Assert.Null(reopened.PublishedSession(Input(bot, 3, Accept, 6).ScopeId, Operation));
        Assert.Null(reopened.GetModel(scope));
        Assert.Null(reopened.GetPersonality(scope));
        Assert.Equal(Session, reopened.GetRoute(scope));
        Assert.False(reopened.Enqueue(input));
        Assert.Null(reopened.Take("telegram", "500"));
        reopened.Bind(scope, Next);

        var observations = new List<string?>();
        var attempts = new List<bool>();
        var pump = Pump(reopened, bot, (request, _) =>
        {
            observations.Add(request.PublishedSession(Operation));
            attempts.Add(request.TryPublish(Operation, "99999999999999999999999999999999", "Retry"));
            return Task.FromResult<MessagingControlResult?>(null);
        });
        pump.Offer(Input(bot, 4, Accept, 5));
        pump.Offer(Input(bot, 5, Accept, 6));
        await pump.DrainAsync(Token);
        Assert.Equal(new string?[] { Session, null }, observations);
        Assert.Equal([false, false], attempts);
        Assert.Equal(Next, reopened.GetRoute(scope));
        Assert.Null(reopened.GetRoute(Input(bot, 6, Accept, 6).ScopeId));
    }

    [Theory]
    [InlineData("/stop")]
    [InlineData("/new")]
    public async Task FreshBarrierAdvancesEvenWhenNoPreviousSessionOrRunningTurn(string barrier)
    {
        var bot = await Bot();
        var control = Input(bot, 1, barrier);
        using (var ledger = new MessageLedger(Database))
        {
            Assert.True(ledger.Enqueue(control));
            ledger.Finish(Take(ledger).Id, "sent");
        }
        using var reopened = new MessageLedger(Database);
        Assert.False(reopened.Enqueue(control));
        Assert.True(reopened.Enqueue(Input(bot, 2, Accept)));
        Assert.Equal(1, Take(reopened).TransferRevision);
        Assert.Null(reopened.GetRoute(control.ScopeId));
    }

    [Fact]
    public async Task LegacyUnrevisionedControlsAreDiscardedAndRoutesRetainedOnUpgrade()
    {
        var bot = await Bot();
        var input = Input(bot, 1, Accept);
        using (var old = new MessageLedger(Database))
        {
            old.Bind(input.ScopeId, Prior);
            old.Bind(input.ScopeId, Next);
            Assert.True(old.Enqueue(input));
        }
        using (var db = Open())
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                ALTER TABLE inbox DROP COLUMN transfer_revision;
                ALTER TABLE inbox DROP COLUMN transfer_at;
                DROP TABLE route_revisions;
                DROP TABLE transfer_identity;
                DROP TABLE transfer_publications;
                """;
            command.ExecuteNonQuery();
        }
        using var ledger = new MessageLedger(Database);
        int callbacks = 0;
        var pump = Pump(ledger, bot, (_, _) =>
        {
            callbacks++;
            return Task.FromResult<MessagingControlResult?>(null);
        });
        await pump.DrainAsync(Token);
        Assert.Empty(_transport.Sent);
        Assert.Equal(0, callbacks);
        Assert.Equal(Next, ledger.GetRoute(input.ScopeId));
        Assert.True(ledger.Enqueue(Input(bot, 2, Accept)));
        Assert.Equal(2, Take(ledger).TransferRevision);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Value { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Value;
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(120001)]
    public async Task ExpiredOrFutureReceiptsCannotDiscloseOrPublish(long advanceMs)
    {
        var bot = await Bot();
        var clock = new Clock();
        using var ledger = new MessageLedger(Database, clock);
        var input = Input(bot, 1, Accept);
        Assert.True(ledger.Enqueue(input));
        var work = Take(ledger);
        Assert.True(ledger.TransferCurrent(work));
        clock.Value = clock.Value.AddMilliseconds(advanceMs);
        Assert.False(ledger.TransferCurrent(work));
        Assert.False(ledger.BeginTransferSend(work, Operation, Session));
        Assert.False(ledger.BeginTransferSend(work));
        Assert.Null(ledger.GetRoute(input.ScopeId));
    }
}
