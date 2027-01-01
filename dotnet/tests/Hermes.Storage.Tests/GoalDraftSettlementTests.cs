using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class GoalDraftReceiptTests
{
    [Theory]
    [InlineData("normal", null, true)]
    [InlineData("normal", "default", true)]
    [InlineData("normal", "unknown", false)]
    [InlineData("normal", "unexpected", false)]
    [InlineData("normal", " ", false)]
    [InlineData("priority", "priority", false)]
    [InlineData("fast", "default", false)]
    [InlineData("", null, false)]
    public void AmbiguousOrUnrequestedUsageConsumesTheReceiptAndLeavesOnlyTheUnknown(
        string requested, string? reported, bool incomplete)
    {
        using var store = new SessionStore(Database);
        string id = New(store);
        var receipt = Begin(store, id);
        Assert.False(store.SettleGoalDraft(receipt, Bill with { Tier = new(requested, reported, incomplete) }));
        Assert.False(store.SettleGoalDraft(receipt, Bill));
        Assert.Equal(new ServiceTierSummary(Model, "normal", null, Zero, 1, 1), Assert.Single(store.ServiceTiers(id)));
        Assert.Equal(Zero, store.Usage().Totals);
    }

    [Theory]
    [InlineData(-1, 0, 0)]
    [InlineData(0, -1, 0)]
    [InlineData(1, 0, -1)]
    [InlineData(1, 0, 2)]
    [InlineData(long.MaxValue, 1, 0)]
    [InlineData(long.MaxValue, 0, 0)]
    [InlineData(0, long.MaxValue, 0)]
    public void InvalidAndOverflowingCountersDoNotDamageExistingUsage(long input, long output, long cached)
    {
        using var store = new SessionStore(Database);
        store.AddUsage(New(store), 1, 1, "other");
        var ticket = Begin(store, New(store));
        Assert.False(store.SettleGoalDraft(ticket, new(input, output, cached)));
        Assert.False(store.SettleGoalDraft(ticket, Bill));
        var report = store.Usage();
        Assert.Equal(new TokenUsage(1, 1), report.Totals);
        Assert.Equal(2, report.Requests);
        Assert.Equal(1, report.UnknownUsageRequests);
    }

    [Fact]
    public void ImportedRequestsAndCacheCountsAreBoundIndependentlyAtProfileScope()
    {
        using var store = new SessionStore(Database);
        string old = store.Create().Id;
        store.AddUsage(old, 0, 0, "legacy", long.MaxValue, DateTimeOffset.UnixEpoch);
        Execute("UPDATE usage_by_day SET requests=9223372036854775807 WHERE session_id=$id", old);
        string id = New(store);
        Assert.Throws<InvalidOperationException>(() => Begin(store, id));
        Assert.Empty(store.ServiceTiers(id));
        Assert.Equal(long.MaxValue, store.Usage().Requests);
        Execute("UPDATE usage_by_day SET requests=1 WHERE session_id=$id", old);
        var ticket = Begin(store, id);
        Assert.False(store.SettleGoalDraft(ticket, Bill));
        Assert.Equal(1, store.Usage().UnknownUsageRequests);
        Assert.Equal(new TokenUsage(0, 0, long.MaxValue), store.Usage().Totals);
    }

    [Fact]
    public void LastAvailableRequestCanSettleWithoutAnIntermediateIncrement()
    {
        using var store = new SessionStore(Database);
        string id = New(store);
        var earlier = Begin(store, id);
        Execute("UPDATE usage_by_day SET requests=9223372036854775806 WHERE session_id=$id", id);
        var latest = Begin(store, id);
        Assert.True(store.SettleGoalDraft(latest, Bill));
        Assert.True(store.SettleGoalDraft(earlier, Zero));
        Assert.Equal(long.MaxValue, store.Usage().Requests);
        Assert.Equal(Bill, store.Usage().Totals);
        Assert.Equal(0, store.Usage().UnknownUsageRequests);
    }

    [Fact]
    public void ReversalNeverErasesAPartialCounterFromAnUnrelatedCall()
    {
        using var store = new SessionStore(Database);
        string id = New(store);
        var ticket = Begin(store, id);
        var day = Assert.Single(store.Usage().Daily).Day;
        store.AddTierUsage(id, Model, Bill with { Tier = new("normal", null, true) },
            new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
        Execute("""
            UPDATE usage_by_day SET requests=1 WHERE session_id=$id;
            UPDATE usage_service_tiers SET requests=1 WHERE session_id=$id
            """, id);
        Assert.False(store.SettleGoalDraft(ticket, Zero));
        Assert.Equal(Bill, store.Usage().Totals);
        Assert.Equal(1, store.Usage().UnknownUsageRequests);
    }

    [Fact]
    public void AStaleDailyCountCannotConsumeAnOlderUnknownEvenAcrossMidnight()
    {
        using var store = new SessionStore(Database);
        string id = New(store);
        var old = Zero with { Tier = new("normal", null, true) };
        var now = DateTimeOffset.UtcNow;
        store.AddTierUsage(id, Model, old, now);
        store.AddTierUsage(id, Model, old, now.AddDays(1));
        var newer = Begin(store, id);
        Execute("""
            UPDATE usage_by_day SET requests=1 WHERE session_id=$id;
            UPDATE usage_service_tiers SET requests=1 WHERE session_id=$id
            """, id);
        Assert.False(store.SettleGoalDraft(newer, Bill));
        Assert.Equal(2, store.Usage().UnknownUsageRequests);
        Assert.Equal(Zero, store.Usage().Totals);
    }

    [Fact]
    public void AFailedLedgerWriteRollsBackReservationAndSettlementIndependently()
    {
        using var store = new SessionStore(Database);
        string id = New(store);
        Execute("""
            CREATE TRIGGER reject_meter BEFORE INSERT ON usage_service_tiers
            BEGIN SELECT RAISE(ABORT,'synthetic conflict'); END
            """, id);
        Assert.Throws<SqliteException>(() => Begin(store, id));
        Assert.Equal(0, store.Usage().Requests);
        Execute("DROP TRIGGER reject_meter", id);
        var ticket = Begin(store, id);
        Execute("""
            CREATE TRIGGER reject_settlement BEFORE INSERT ON usage_service_tiers WHEN new.incomplete=0
            BEGIN SELECT RAISE(ABORT,'synthetic conflict'); END
            """, id);
        Assert.Throws<SqliteException>(() => store.SettleGoalDraft(ticket, Bill));
        Execute("DROP TRIGGER reject_settlement", id);
        Assert.False(store.SettleGoalDraft(ticket, Bill));
        Assert.Equal(1, store.Usage().UnknownUsageRequests);
        Assert.Equal(Zero, store.Usage().Totals);
        Assert.Equal(0, store.Get(id)!.InputTokens);
    }

    [Fact]
    public void ImportedHistoryRetainsCountsAndNeedsFreshAuthority()
    {
        using var source = new SessionStore(Database);
        string id = New(source);
        source.Append(id, new("user", "private text"));
        source.SetGoal(id, "private goal", 3);
        var first = Begin(source, id, source.GetGoal(id)!.Revision);
        var pending = Begin(source, id, source.GetGoal(id)!.Revision);
        Assert.True(source.SettleGoalDraft(first, Bill));
        string json = source.ExportJson(id);
        Assert.DoesNotContain("private goal", json);
        Assert.DoesNotContain(Route.Id, json);
        using var copy = new SessionStore(":memory:");
        var chat = copy.ImportJson(json);
        Assert.Equal(source.ServiceTiers(id), copy.ServiceTiers(chat.Id));
        Assert.Equal(source.Usage().Models, copy.Usage().Models);
        Assert.False(copy.SettleGoalDraft(pending, Bill));
        Assert.Null(copy.GetGoal(chat.Id));
        Assert.Throws<InvalidOperationException>(() => Begin(copy, chat.Id));
        copy.ChangeDestination(chat.Id, null, chat.Model, chat.MessageCount, Route, Model);
        var reviewed = Begin(copy, chat.Id);
        Assert.True(copy.SettleGoalDraft(reviewed, Zero));
        Assert.Equal(3, copy.Usage().Requests);
        Assert.Equal(1, copy.Usage().UnknownUsageRequests);
        Assert.Equal(Bill, copy.Usage().Totals);
        var branch = source.Branch(id);
        Assert.Empty(source.ServiceTiers(branch.Id));
        Assert.True(source.SettleGoalDraft(pending, Zero));
        Assert.Equal(1, copy.Usage().UnknownUsageRequests);
    }

    [Fact]
    public void ADatabaseCopyWithMatchingIdsAndOriginalTimestampsCannotSettleTheLiveTicket()
    {
        string live = Directory.CreateDirectory(Path.Combine(_root.FullName, "live")).FullName;
        string backup = Directory.CreateDirectory(Path.Combine(_root.FullName, "backup")).FullName;
        string database = Path.Combine(live, "conversations.db");
        string copy = Path.Combine(backup, "conversations.db");
        using var store = new SessionStore(database);
        string id = New(store);
        var ticket = Begin(store, id);
        using (var original = new SqliteConnection($"Data Source={database};Pooling=false"))
        using (var destination = new SqliteConnection($"Data Source={copy};Pooling=false"))
        {
            original.Open();
            destination.Open();
            original.BackupDatabase(destination);
        }
        using (var restored = new SessionStore(copy))
        {
            Assert.Equal(store.ReviewModel(id), restored.ReviewModel(id));
            Assert.False(restored.SettleGoalDraft(ticket, Bill));
            Assert.Equal(1, restored.Usage().UnknownUsageRequests);
        }
        if (OperatingSystem.IsWindows()) return; // Windows holds the open database against renames.
        Directory.Move(live, live + ".previous");
        Directory.Move(backup, live);
        Assert.Throws<IOException>(() => store.SettleGoalDraft(ticket, Bill));
        store.Dispose();
        using var replacement = new SessionStore(database);
        Assert.False(replacement.SettleGoalDraft(ticket, Bill));
        Assert.Equal(1, replacement.Usage().UnknownUsageRequests);
        Assert.Equal(Zero, replacement.Usage().Totals);
    }
}
