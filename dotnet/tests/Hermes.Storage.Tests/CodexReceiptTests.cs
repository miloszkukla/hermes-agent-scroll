using System.Text.Json.Nodes;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class CodexReceiptTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesCodexUsage-");
    private string Database => Path.Combine(_root.FullName, "conversations.db");
    private const string Model = "synthetic.chat";
    private const string Meter = "codex-app-server/" + Model;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static SessionRoute Route() => new(Guid.NewGuid().ToString("N"), SessionStore.CodexOrigin);
    public void Dispose() => _root.Delete(true);

    private static LiveBoundary Prompt(SessionStore store, ChatMessage? message = null, string? workspace = null,
        string model = Model, SessionRoute? route = null)
    {
        var chat = store.CreateBound(null, workspace, model, route ?? Route());
        store.Append(chat.Id, message ?? new("user", "private question"));
        return store.ReadLiveBoundary(chat.Id);
    }

    private object? Scalar(string sql, string? id = null)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        if (id != null) command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar();
    }

    [Fact]
    public void UnknownDispatchSurvivesReopeningWithoutGrantingAReplayOrSettlement()
    {
        CodexReceipt receipt;
        LiveBoundary expected;
        using (var owner = new SessionStore(Database))
        {
            expected = Prompt(owner);
            var prior = owner.Get(expected.SessionId);
            receipt = owner.BeginCodexRequest(expected, Token);
            Assert.Equal(prior, owner.Get(expected.SessionId));
            Assert.Equal(expected, owner.ReadLiveBoundary(expected.SessionId));
            Assert.Equal(1L, Scalar("SELECT count(*) FROM codex_dispatches"));
            Assert.DoesNotContain("private question", receipt.ToString());
        }
        using var reopened = new SessionStore(Database);
        Assert.Throws<InvalidOperationException>(() => reopened.BeginCodexRequest(expected, Token));
        Assert.False(reopened.SettleCodexRequest(receipt, new(5, 6)));
        var report = reopened.Usage();
        Assert.Equal(1, report.Requests);
        Assert.Equal(1, report.UnknownUsageRequests);
        Assert.Equal(new ModelUsage(Meter, new(0, 0), 1), Assert.Single(report.Models));
        var day = Assert.Single(report.Daily);
        Assert.Equal(1, day.Requests);
        var counted = reopened.Usage(day.Day, day.Day, countsOnly: true);
        Assert.Equal(1, counted.UnknownUsageRequests);
        Assert.Empty(counted.Models);
        Assert.Empty(Assert.Single(counted.Sessions).Title);
        Assert.Equal(0, reopened.Usage(through: day.Day.AddDays(-1)).UnknownUsageRequests);
        Assert.Equal(0, reopened.Usage(from: day.Day.AddDays(1)).UnknownUsageRequests);
        Assert.Single(reopened.Messages(expected.SessionId));
        using var other = new SessionStore(Database, "other");
        Assert.Empty(other.Usage().Sessions);
        Assert.Equal(0, other.Usage().UnknownUsageRequests);
        Assert.Throws<InvalidOperationException>(() => other.BeginCodexRequest(expected, Token));
    }

    [Theory]
    [InlineData("unpublished")]
    [InlineData("published")]
    [InlineData("archive")]
    [InlineData("provider")]
    [InlineData("compact")]
    public void LateBillingRemainsOnTheOriginalRouteAndDoesNotPublishText(string change)
    {
        using var owner = new SessionStore(Database);
        var prompt = Prompt(owner);
        string id = prompt.SessionId;
        var receipt = owner.BeginCodexRequest(prompt, Token);
        using var peer = new SessionStore(Database);
        switch (change)
        {
            case "published": peer.Append(id, new("assistant", "already published")); break;
            case "archive": peer.Archive(id, true); break;
            case "provider": peer.ChangeDestination(id, prompt.Route, Model, 1, new("other", "Other"), "replacement"); break;
            case "compact": peer.Compact(id, prompt.LastSequence, new("user", "hidden summary")); break;
        }
        var prior = peer.Messages(id);
        var confirmed = new TokenUsage(17, 5, 10);
        Assert.False(peer.SettleCodexRequest(receipt, confirmed));
        Assert.False(owner.SettleCodexRequest(new CodexReceipt(), confirmed));
        Assert.True(owner.SettleCodexRequest(receipt, confirmed));
        Assert.False(owner.SettleCodexRequest(receipt, new(1, 1)));
        var report = peer.Usage();
        Assert.Equal(0, report.UnknownUsageRequests);
        Assert.Equal(new ModelUsage(Meter, confirmed, 1), Assert.Single(report.Models));
        Assert.Equal(confirmed, Assert.Single(report.Sessions).Totals);
        Assert.Equal(confirmed, Assert.Single(report.Daily).Totals);
        Assert.Equal(prior, peer.Messages(id));
        Assert.Equal(17, peer.Get(id)!.InputTokens);
        Assert.Equal(5, peer.Get(id)!.OutputTokens);
        Assert.Throws<InvalidOperationException>(() => owner.BeginCodexRequest(prompt, Token));
    }

    [Fact]
    public async Task CompetingReservationsAndSettlementRacesChargeOnce()
    {
        using var first = new SessionStore(Database);
        using var second = new SessionStore(Database);
        var current = Prompt(first);
        Task<(SessionStore Owner, CodexReceipt? Ticket)> Reserve(SessionStore store) => Task.Run(() =>
        {
            try { return (store, (CodexReceipt?)store.BeginCodexRequest(current, Token)); }
            catch (InvalidOperationException) { return (store, null); }
        }, Token);
        var calls = await Task.WhenAll(Reserve(first), Reserve(second));
        var winner = Assert.Single(calls, row => row.Ticket != null);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            winner.Owner.SettleCodexRequest(winner.Ticket!, new(12, 4, 6)), Token)));
        Assert.Single(results, value => value);
        Assert.Equal(new ModelUsage(Meter, new(12, 4, 6), 1), Assert.Single(first.Usage().Models));
    }

    [Fact]
    public void TwoPromptsHaveIndependentReceiptsIncludingAnExplicitZeroAndAnUnknown()
    {
        using var store = new SessionStore(Database);
        var first = Prompt(store);
        var receipt = store.BeginCodexRequest(first, Token);
        store.Append(first.SessionId, new("user", "next question"));
        var next = store.BeginCodexRequest(store.ReadLiveBoundary(first.SessionId), Token);
        store.BeginCodexRequest(Prompt(store), Token);
        Assert.True(store.SettleCodexRequest(next, new(0, 0)));
        Assert.Equal(2, store.Usage().UnknownUsageRequests);
        var current = store.ReadContext(first.SessionId, false, null, Token, privateReport: true).Usage!;
        Assert.Equal(2, current.Requests);
        Assert.Equal(1, current.UnknownUsageRequests);
        Assert.True(store.SettleCodexRequest(receipt, new(13, 7, 9)));
        Assert.Equal(1, store.Usage().UnknownUsageRequests);
        Assert.Equal(new ModelUsage(Meter, new(13, 7, 9), 3), Assert.Single(store.Usage().Models));
    }

    [Theory]
    [InlineData("wrong-route")]
    [InlineData("forged-route")]
    [InlineData("malformed-model")]
    [InlineData("credential")]
    [InlineData("workspace")]
    [InlineData("assistant")]
    [InlineData("tool")]
    [InlineData("attachment")]
    [InlineData("reasoning")]
    [InlineData("empty")]
    [InlineData("oversized")]
    [InlineData("archive")]
    [InlineData("queue")]
    [InlineData("compacted")]
    [InlineData("edited")]
    [InlineData("stale")]
    [InlineData("api")]
    public void InvalidOrStaleBoundaryCannotCreateACharge(string reason)
    {
        using var store = new SessionStore(Database);
        ChatMessage message = reason switch
        {
            "assistant" => new("assistant", "reply"),
            "tool" => new("user", "user", ToolCalls: [new("id", "example", "{}")]),
            "attachment" => new("user", "user", Attachments: [new("file", "text/plain", "eA==")]),
            "reasoning" => new("user", "user", Reasoning: "hidden"),
            "empty" => new("user", "  \t\n"),
            "oversized" => new("user", new string('a', 131073)),
            _ => new("user", "question")
        };
        var route = reason == "wrong-route" ? Route() with { Origin = "Other" } : Route();
        var model = reason switch { "malformed-model" => "model/sub", "credential" => "sk-placeholder", _ => Model };
        var boundary = Prompt(store, message, reason == "workspace" ? _root.FullName : null, model, route);
        var id = boundary.SessionId;
        switch (reason)
        {
            case "archive": store.Archive(id, true); break;
            case "queue": store.EnqueueInput(id, "queued", []); break;
            case "compacted": store.Compact(id, boundary.LastSequence, new("user", "collapsed")); break;
            case "edited": Scalar("UPDATE messages SET content='other' WHERE session_id=$id", id); break;
            case "stale": store.Append(id, new("user", "question")); break;
            case "api": Scalar("INSERT INTO api_managed VALUES($id)", id); break;
            case "forged-route": boundary = boundary with { Route = Route() }; break;
        }
        Assert.Throws<InvalidOperationException>(() => store.BeginCodexRequest(boundary, Token));
        Assert.Equal(0, store.Usage().Requests);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM codex_dispatches"));
    }

    [Theory]
    [InlineData(-1, 1, 0)]
    [InlineData(2, -1, 1)]
    [InlineData(3, 5, -1)]
    [InlineData(2, 5, 3)]
    [InlineData(long.MaxValue, 1, 0)]
    [InlineData(long.MaxValue, 0, 0)]
    public void InvalidOrOverflowingCountersCloseAsUnknown(long input, long output, long cached)
    {
        using var store = new SessionStore(Database);
        var prompt = Prompt(store);
        store.AddUsage(prompt.SessionId, 1, 1, "other");
        var receipt = store.BeginCodexRequest(prompt, Token);
        Assert.False(store.SettleCodexRequest(receipt, new(input, output, cached)));
        Assert.False(store.SettleCodexRequest(receipt, new(12, 4)));
        var report = store.Usage();
        Assert.Equal(new TokenUsage(1, 1), report.Totals);
        Assert.Equal(2, report.Requests);
        Assert.Equal(1, report.UnknownUsageRequests);
    }

    [Fact]
    public void ImportedProfileCountersCannotOverflowAcrossDifferentDaysOrModels()
    {
        using var store = new SessionStore(Database);
        var old = store.Create();
        store.AddUsage(old.Id, 0, 0, "old", long.MaxValue, DateTimeOffset.UnixEpoch);
        var prompt = Prompt(store);
        Scalar("UPDATE usage_by_day SET requests=9223372036854775807 WHERE session_id=$id", old.Id);
        Assert.Throws<InvalidOperationException>(() => store.BeginCodexRequest(prompt, Token));
        Assert.Equal(long.MaxValue, store.Usage().Requests);
        Scalar("UPDATE usage_by_day SET requests=1 WHERE session_id=$id", old.Id);
        var receipt = store.BeginCodexRequest(prompt, Token);
        Assert.False(store.SettleCodexRequest(receipt, new(1, 1, 1)));
        Assert.Equal(1, store.Usage().UnknownUsageRequests);
        Assert.Equal(new TokenUsage(0, 0, long.MaxValue), store.Usage().Totals);
    }

    [Fact]
    public void NormalTurnsCanContinueAndPrivateRewindDoesNotMoveOrCopyATicket()
    {
        using var store = new SessionStore(Database);
        var first = Prompt(store);
        string id = first.SessionId;
        var receipt = store.BeginCodexRequest(first, Token);
        Assert.True(store.SettleCodexRequest(receipt, new(5, 2)));
        store.Append(id, new("assistant", "first answer"));
        var second = store.Append(id, new("user", "another question"));
        var next = store.BeginCodexRequest(store.ReadLiveBoundary(id), Token);
        store.Append(id, new("assistant", "second answer"));
        var child = store.BranchBefore(store.SelectPromptBySequence(id, second.Sequence, Token), "new draft");
        Assert.True(store.SettleCodexRequest(next, new(7, 3)));
        Assert.Equal(0, store.ReadContext(child.Id, false, null, Token, privateReport: true).Usage!.Requests);
        Assert.Equal(2, store.Messages(child.Id).Count);
        Assert.Equal(new ModelUsage(Meter, new(12, 5), 2), Assert.Single(store.Usage().Models));
        store.Delete(id);
        Assert.Single(store.List());
        Assert.Equal(0L, Scalar("SELECT count(*) FROM codex_dispatches"));
    }

    [Fact]
    public void InterruptedDatabaseWritesCannotLeaveATornReservationOrSettlement()
    {
        using var store = new SessionStore(Database);
        var prompt = Prompt(store);
        Scalar("CREATE TRIGGER reject_charge BEFORE INSERT ON usage_codex_unknown BEGIN SELECT RAISE(ABORT,'fixture'); END");
        Assert.Throws<SqliteException>(() => store.BeginCodexRequest(prompt, Token));
        Assert.Equal(0, store.Usage().Requests);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM codex_dispatches"));
        Scalar("DROP TRIGGER reject_charge");
        var receipt = store.BeginCodexRequest(prompt, Token);
        Scalar("CREATE TRIGGER reject_confirm BEFORE DELETE ON usage_codex_unknown BEGIN SELECT RAISE(ABORT,'fixture'); END");
        Assert.Throws<SqliteException>(() => store.SettleCodexRequest(receipt, new(5, 2)));
        Assert.Equal(1, store.Usage().UnknownUsageRequests);
        Assert.Equal(new TokenUsage(0, 0), store.Usage().Totals);
        Scalar("DROP TRIGGER reject_confirm");
        Assert.True(store.SettleCodexRequest(receipt, new(5, 2)));
        Assert.Equal(new TokenUsage(5, 2), store.Usage().Totals);
    }

    [Fact]
    public void ExistingDatabaseTotalsAreLeftAloneWhenTheReceiptTablesAreIntroduced()
    {
        using (var original = new SessionStore(Database))
            original.AddUsage(original.Create().Id, 17, 4, Meter, 10);
        Scalar("DROP TABLE codex_dispatches; DROP TABLE usage_codex_unknown");
        using var reopened = new SessionStore(Database);
        Assert.Equal(new ModelUsage(Meter, new(17, 4, 10), 1), Assert.Single(reopened.Usage().Models));
        Assert.Equal(0, reopened.Usage().UnknownUsageRequests);
        reopened.BeginCodexRequest(Prompt(reopened), Token);
        Assert.Equal(2, reopened.Usage().Requests);
        Assert.Equal(1, reopened.Usage().UnknownUsageRequests);
    }

    [Fact]
    public void NativeJsonTransfersAggregatesWithoutTicketsAndRejectsTamperedOrOverlappingClaims()
    {
        using var source = new SessionStore(Database);
        var prompt = Prompt(source);
        var pending = source.BeginCodexRequest(prompt, Token);
        var day = Assert.Single(source.Usage().Daily).Day;
        source.AddTierUsage(prompt.SessionId, Meter, new(7, 3, 5) { Tier = new("priority", null, true) },
            new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
        string json = source.ExportJson(prompt.SessionId);
        string ticket = Assert.IsType<string>(Scalar("SELECT ticket FROM codex_dispatches"));
        Assert.DoesNotContain(ticket, json);
        Assert.DoesNotContain(prompt.Route!.Id, json);
        using var copy = new SessionStore(":memory:");
        var imported = copy.ImportJson(json);
        Assert.False(copy.SettleCodexRequest(pending, new(1, 1)));
        Assert.Null(copy.Destination(imported.Id).Route);
        Assert.Equal(source.Usage().Models, copy.Usage().Models);
        Assert.Equal(2, copy.Usage().UnknownUsageRequests);
        Assert.Contains("codex_unknown_requests", copy.ExportJson(imported.Id));
        foreach (var (key, value) in new (string, object)[]
        {
            ("codex_unknown_requests", 0), ("codex_unknown_requests", -1), ("codex_unknown_requests", "1"),
            ("codex_unknown_requests", 2), ("codex_unknown_requests", 3), ("model", "different"),
            ("model", "codex-app-server/sk-fixture"), ("model", "codex-app-server/model/path")
        })
        {
            var invalid = JsonNode.Parse(json)!;
            invalid["_hermes_dotnet_usage"]![0]![key] = JsonValue.Create(value);
            Assert.Throws<InvalidDataException>(() => copy.ImportJson(invalid.ToJsonString()));
            Assert.Single(copy.List());
        }
    }

    [Fact]
    public void CancellationApiConversionAndDeletionNeverGrantSettlementOrCopyReceiptsToBranches()
    {
        using var store = new SessionStore(Database);
        var prompt = Prompt(store);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => store.BeginCodexRequest(prompt, cancel.Token));
        Assert.Equal(0, store.Usage().Requests);
        var ticket = store.BeginCodexRequest(prompt, Token);
        var branch = store.Branch(prompt.SessionId);
        Assert.Equal(0, store.ReadContext(branch.Id, false, null, Token, privateReport: true).Usage!.Requests);
        Scalar("INSERT INTO api_managed VALUES($id)", prompt.SessionId);
        Assert.False(store.SettleCodexRequest(ticket, new(3, 1)));
        Assert.Equal(1, store.Usage().UnknownUsageRequests);
        store.Delete(prompt.SessionId);
        Assert.False(store.SettleCodexRequest(ticket, new(3, 1)));
        Assert.Equal(0, store.Usage().Requests);
        Assert.Equal(0, store.Usage().UnknownUsageRequests);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM codex_dispatches"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM usage_codex_unknown"));
    }
}
