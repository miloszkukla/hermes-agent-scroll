using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class GoalDraftReceiptTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesGoalDraft-");
    private string Database => Path.Combine(_root.FullName, "conversations.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Model = "synthetic/model-1";
    private static readonly SessionRoute Route = new(new string('F', 64), "https://provider.invalid");
    private static readonly TokenUsage Bill = new(23, 7, 11);
    private static readonly TokenUsage Zero = new(0, 0);

    public void Dispose() => _root.Delete(true);

    private static GoalDraftReceipt Begin(SessionStore store, string id, long goal = 0)
    {
        var (chat, revision) = store.ReviewModel(id);
        return store.BeginGoalDraft(chat, revision, goal, Model, Token);
    }

    private static string New(SessionStore store) => store.CreateBound(null, null, Model, Route).Id;

    private object? Execute(string sql, string id)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar();
    }

    [Fact]
    public void OneBlankChatChargeRemainsUnknownAcrossRestartWithoutAnyReplayKey()
    {
        GoalDraftReceipt receipt;
        string id;
        using (var store = new SessionStore(Database))
        {
            id = New(store);
            var prior = store.Get(id);
            var review = store.ReviewModel(id);
            receipt = Begin(store, id);
            Assert.Equal(prior, store.Get(id));
            Assert.Equal(review, store.ReviewModel(id));
            Assert.DoesNotContain(Model, receipt.ToString());
            Assert.DoesNotContain(id, receipt.ToString());
            Assert.Empty(store.Messages(id));
            Assert.Null(store.GetGoal(id));
        }
        using var reopened = new SessionStore(Database);
        Assert.False(reopened.SettleGoalDraft(receipt, Bill));
        Assert.False(reopened.SettleGoalDraft(new GoalDraftReceipt(), Bill));
        var report = reopened.Usage();
        Assert.Equal(1, report.Requests);
        Assert.Equal(1, report.UnknownUsageRequests);
        Assert.Equal(new ServiceTierSummary(Model, "normal", null, Zero, 1, 1), Assert.Single(report.ServiceTiers));
        Assert.Equal(new ModelUsage(Model, Zero, 1), Assert.Single(report.Models));
        var counts = reopened.Usage(countsOnly: true);
        Assert.Equal(1, counts.UnknownUsageRequests);
        Assert.Empty(counts.ServiceTiers);
        Assert.Empty(counts.Models);
        var next = Begin(reopened, id);
        Assert.True(reopened.SettleGoalDraft(next, Bill));
        Assert.Equal(1, reopened.Usage().UnknownUsageRequests);
        Assert.Equal(new ModelUsage(Model, Bill, 2), Assert.Single(reopened.Usage().Models));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("normal")]
    [InlineData("default")]
    [InlineData("standard")]
    [InlineData("priority")]
    [InlineData("fast")]
    [InlineData("ultrafast")]
    [InlineData("flex")]
    [InlineData("auto")]
    [InlineData("batch")]
    [InlineData("scale")]
    public void FinalCountersKeepTheOriginalUtcDayAndCanonicalReportedTier(string? reported)
    {
        using var store = new SessionStore(Database);
        var id = store.CreateBound(null, _root.FullName, null, Route).Id;
        store.SaveDraft(id, "existing private draft");
        var prior = store.SetGoal(id, "private goal", 3);
        var review = store.ReviewModel(id);
        var ticket = Begin(store, id, prior.Revision);
        var day = Assert.Single(store.Usage().Daily).Day;
        store.AddUsage(New(store), 1, 2, Model, timestamp: DateTimeOffset.UnixEpoch);
        Assert.True(store.SettleGoalDraft(ticket, Bill with { Tier = new("normal", reported) }));
        Assert.False(store.SettleGoalDraft(ticket, Bill));
        var report = store.Usage(day, day);
        Assert.Equal(new DailyUsage(day, Bill, 1), Assert.Single(report.Daily));
        Assert.Equal(0, report.UnknownUsageRequests);
        Assert.Equal(new ServiceTierSummary(Model, "normal", reported == "" ? null : reported, Bill, 1, 0),
            Assert.Single(report.ServiceTiers));
        Assert.Equal(review, store.ReviewModel(id));
        Assert.Equal("existing private draft", store.Get(id)!.Draft);
        Assert.Equal(prior.Revision, store.GetGoal(id)!.Revision);
        Assert.Equal(0, store.GetGoal(id)!.TurnsUsed);
        Assert.Empty(store.Messages(id));
        Assert.Equal(2, store.Usage().Requests);
        Assert.Equal(1, store.Usage(through: day.AddDays(-1)).Requests);
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("model")]
    [InlineData("history")]
    [InlineData("goal")]
    public void DispatchSurvivesSubsequentUnrelatedChanges(string change)
    {
        using var owner = new SessionStore(Database);
        using var peer = new SessionStore(Database);
        var id = New(owner);
        var ticket = Begin(owner, id);
        switch (change)
        {
            case "archive": peer.Archive(id, true); break;
            case "model": peer.ChangeDestination(id, Route, Model, 0, Route, "other"); break;
            case "history": peer.Append(id, new("user", "new input")); break;
            case "goal": peer.SetGoal(id, "new goal", 5); break;
        }
        Assert.False(peer.SettleGoalDraft(ticket, Bill));
        Assert.True(owner.SettleGoalDraft(ticket, Bill));
        Assert.Equal(new ModelUsage(Model, Bill, 1), Assert.Single(peer.Usage().Models));
        Assert.Equal(0, peer.Usage().UnknownUsageRequests);
    }

    [Fact]
    public async Task SimultaneousTicketsAndRepeatedCallbacksOnlyReclassifyTheirOwnRequests()
    {
        using var owner = new SessionStore(Database);
        using var peer = new SessionStore(Database);
        string id = New(owner);
        var unknown = new TokenUsage(13, 3, 5) { Tier = new("normal", null, true) };
        owner.AddTierUsage(id, Model, unknown);
        owner.AddTierUsage(id, Model, Bill with { Tier = new("normal", "default") });
        owner.AddTierUsage(id, Model, Zero with { Tier = new("priority", null, true) });
        var first = Begin(owner, id);
        var second = Begin(peer, id);
        var missing = Begin(owner, id);
        var attempts = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            owner.SettleGoalDraft(first, Bill with { Tier = new("normal", "default") }), Token));
        Assert.Single(await Task.WhenAll(attempts), result => result);
        Assert.False(owner.SettleGoalDraft(second, Bill));
        Assert.True(peer.SettleGoalDraft(second, Zero));
        Assert.False(owner.SettleGoalDraft(missing, Bill with { Tier = new("normal", null, true) }));
        Assert.False(owner.SettleGoalDraft(missing, Bill));
        var report = owner.Usage();
        Assert.Equal(6, report.Requests);
        Assert.Equal(3, report.UnknownUsageRequests);
        Assert.Equal(new TokenUsage(59, 17, 27), report.Totals);
        var absent = Assert.Single(report.ServiceTiers, t => t.RequestedTier == "normal" && t.ReportedTier == null);
        Assert.Equal(3, absent.Requests);
        Assert.Equal(2, absent.UnknownUsageRequests);
        Assert.Equal(unknown with { Tier = null }, absent.Totals);
        var regular = Assert.Single(report.ServiceTiers, t => t.ReportedTier == "default");
        Assert.Equal(2, regular.Requests);
        Assert.Equal(new TokenUsage(46, 14, 22), regular.Totals);
        Assert.Equal(1, Assert.Single(report.ServiceTiers, t => t.RequestedTier == "priority").UnknownUsageRequests);
    }
}
