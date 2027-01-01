using System.Text.Json;
using System.Text.Json.Nodes;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class ServiceTierTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesTier-");
    private string Database => Path.Combine(_root.FullName, "conversations.db");
    private static readonly DateOnly Day = new(2026, 12, 31);
    private static readonly DateTimeOffset First = new(2027, 1, 1, 1, 30, 0, TimeSpan.FromHours(5));
    private static readonly DateTimeOffset Second = First.AddDays(1);

    private static TokenUsage Call(string requested, string? reported, bool unknown = false) =>
        new(12, 8, 4) { Tier = new(requested, reported, unknown) };

    public void Dispose() => _root.Delete(true);

    private void Execute(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void ColdAdmissionNeverTreatsMetadataDraftsOrHiddenSummariesAsChatHistory()
    {
        using var store = new SessionStore(Database);
        using var other = new SessionStore(Database, "other");
        var id = store.Create("Title").Id;
        store.SaveDraft(id, "draft");
        store.EnsureSystemPrompt(id, "hidden prefix");
        Assert.False(store.HasFastHistory(id));
        store.Append(id, new("system", "prompt"));
        var last = store.Append(id, new("developer", "additional prompt"));
        Assert.False(store.HasFastHistory(id));
        store.Compact(id, last.Sequence, new("user", "hidden summary"));
        Assert.False(store.HasFastHistory(id));
        Assert.Throws<KeyNotFoundException>(() => other.HasFastHistory(id));
        Assert.Throws<KeyNotFoundException>(() => store.HasFastHistory(store.Create(apiManaged: true).Id));
        store.Delete(id);
        Assert.Throws<KeyNotFoundException>(() => store.HasFastHistory(id));
    }

    [Theory]
    [InlineData("user")]
    [InlineData("assistant")]
    [InlineData("tool")]
    public void AnyVisibleChatRoleCountsEvenAfterCompactionAndArchivalWithoutReadingPayloads(string role)
    {
        using var store = new SessionStore(Database);
        var id = store.Create().Id;
        var message = store.Append(id, new(role, "chat row"));
        Assert.True(store.HasFastHistory(id));
        store.Compact(id, message.Sequence, new("system", "hidden summary"));
        store.Archive(id, true);
        Execute($"UPDATE messages SET attachments='invalid fixture' WHERE id={message.Sequence}");
        Assert.True(store.HasFastHistory(id));
    }

    [Fact]
    public void CompletedPartialAndMissingUsageAreCountedOnceAcrossReopensAndUtcWindows()
    {
        string id;
        using (var store = new SessionStore(Database))
        {
            id = store.Create("Private title", model: "changed").Id;
            store.AddUsage(id, 3, 5, "model", timestamp: First);
            store.AddTierUsage(id, "model", Call("normal", "default"), First);
            store.AddTierUsage(id, "model", Call("normal", "default", true), First);
            store.AddTierUsage(id, "model", new(0, 0) { Tier = new("priority", null, true) }, First);
            store.AddTierUsage(id, "Model", Call("priority", "unknown"), Second);
            store.AddTierUsage(id, "Model", Call("priority", "unknown"), Second);
            store.Archive(id, true);
        }
        using var reopened = new SessionStore(Database);
        var all = reopened.Usage();
        Assert.Equal(6, all.Requests);
        Assert.Equal(2, all.UnknownUsageRequests);
        Assert.Equal(new TokenUsage(51, 37, 16), all.Totals);
        Assert.Equal(new SessionUsage(id, "Private title", true, all.Totals, 6), Assert.Single(all.Sessions));
        Assert.Equal(new ModelUsage("model", new(27, 21, 8), 4), all.Models[0]);
        Assert.Equal(new ModelUsage("Model", new(24, 16, 8), 2), all.Models[1]);
        Assert.Equal(3, all.ServiceTiers.Count);
        Assert.Equal(all.ServiceTiers, reopened.ServiceTiers(id));
        var first = reopened.Usage(Day, Day);
        Assert.Equal(new DailyUsage(Day, new(27, 21, 8), 4), Assert.Single(first.Daily));
        Assert.Equal(2, first.UnknownUsageRequests);
        var normal = Assert.Single(first.ServiceTiers, t => t.RequestedTier == "normal");
        Assert.Equal(2, normal.Requests);
        Assert.Equal(1, normal.UnknownUsageRequests);
        Assert.Equal(new TokenUsage(24, 16, 8), normal.Totals);
        Assert.Equal(new TokenUsage(12, 8, 4), normal.Unpriced);
        var missing = Assert.Single(first.ServiceTiers, t => t.RequestedTier == "priority");
        Assert.Null(missing.ReportedTier);
        Assert.Equal(1, missing.UnknownUsageRequests);
        Assert.Equal(new TokenUsage(0, 0), missing.Totals);
        var last = reopened.Usage(from: Day.AddDays(1));
        Assert.Equal(0, last.UnknownUsageRequests);
        Assert.Equal(new ServiceTierSummary("Model", "priority", "unknown", new(24, 16, 8), 2, 0),
            Assert.Single(last.ServiceTiers));
        Assert.Empty(reopened.Usage(through: Day.AddDays(-1)).ServiceTiers);
    }

    [Fact]
    public void SessionProfilePrivacyAndDeletionAlsoApplyToTheTierBreakdown()
    {
        using var one = new SessionStore(Database);
        using var two = new SessionStore(Database, "second");
        var id = one.Create("Private title").Id;
        one.AddTierUsage(id, "private-model", Call("ultrafast", "scale", true));
        var another = one.Create().Id;
        one.AddTierUsage(another, "second-model", Call("fast", "fast"));
        Assert.Single(one.ServiceTiers(id));
        Assert.Empty(one.ServiceTiers(one.Branch(id).Id));
        Assert.Throws<KeyNotFoundException>(() => one.ServiceTiers(one.Create(apiManaged: true).Id));
        Assert.Throws<KeyNotFoundException>(() => two.ServiceTiers(id));
        Assert.Throws<KeyNotFoundException>(() => two.AddTierUsage(id, "model", Call("fast", "fast")));
        Assert.Empty(two.Usage().ServiceTiers);
        var counts = one.Usage(countsOnly: true);
        Assert.Empty(counts.ServiceTiers);
        Assert.Empty(counts.Models);
        Assert.Equal(1, counts.UnknownUsageRequests);
        Assert.Equal(2, counts.Requests);
        Assert.Equal(new TokenUsage(24, 16, 8), counts.Totals);
        string json = JsonSerializer.Serialize(counts);
        foreach (var secret in new[] { "private-model", "Private title", "ultrafast", "scale" })
            Assert.DoesNotContain(secret, json);
        one.Delete(id);
        Assert.Equal("second-model", Assert.Single(one.Usage().ServiceTiers).Model);
        Assert.Equal(0, one.Usage().UnknownUsageRequests);
        Assert.Throws<KeyNotFoundException>(() => one.ServiceTiers(id));
    }

    [Fact]
    public void ExistingDatabaseKeepsStandardRowsWithoutInventedTierHistory()
    {
        string id;
        using (var store = new SessionStore(Database))
        {
            id = store.Create().Id;
            store.AddUsage(id, 7, 9, "model", 4, First);
        }
        Execute("DROP TABLE usage_service_tiers");
        using var upgraded = new SessionStore(Database);
        Assert.Empty(upgraded.Usage().ServiceTiers);
        upgraded.AddTierUsage(id, "model", Call("fast", "standard"), First);
        Assert.Equal(new ModelUsage("model", new(19, 17, 8), 2), Assert.Single(upgraded.Usage().Models));
        Assert.Equal(new TokenUsage(12, 8, 4), Assert.Single(upgraded.ServiceTiers(id)).Unpriced);
    }

    [Fact]
    public void InvalidOrFailedTierWritesCannotLeaveOrdinaryCharges()
    {
        using var store = new SessionStore(Database);
        string id = store.Create().Id;
        foreach (var usage in new[] { new TokenUsage(7, 9), Call("wrong", "fast"), Call("normal", "unexpected"),
            Call("fast", ""), Call("fast", null) with { InputTokens = -1 } })
            Assert.ThrowsAny<ArgumentException>(() => store.AddTierUsage(id, "model", usage));
        foreach (var model in new[] { "", " model", "model\ninput", new string('a', 4097) })
            Assert.Throws<ArgumentException>(() => store.AddTierUsage(id, model, Call("fast", null)));
        Execute("CREATE TRIGGER reject_tier BEFORE INSERT ON usage_service_tiers BEGIN SELECT RAISE(ABORT,'fixture'); END");
        Assert.Throws<SqliteException>(() => store.AddTierUsage(id, "model", Call("priority", null)));
        Assert.Equal(0, store.Get(id)!.InputTokens);
        Assert.Equal(0, store.Usage().Requests);
        Assert.Empty(store.Usage().ServiceTiers);
    }

    [Fact]
    public void NativeJsonRestoresEachTierAndRejectsMismatchedCountersAtomically()
    {
        using var store = new SessionStore(":memory:");
        var id = store.Create().Id;
        store.AddTierUsage(id, "model", Call("fast", null, true), First);
        store.AddTierUsage(id, "model", Call("priority", "priority"), First);
        store.AddUsage(id, 7, 2, "model", timestamp: Second);
        string json = store.ExportJson(id);
        using var copy = new SessionStore(":memory:");
        var chat = copy.ImportJson(json);
        Assert.Equal(store.ServiceTiers(id), copy.ServiceTiers(chat.Id));
        Assert.Equal(store.Usage().Models, copy.Usage().Models);
        foreach (var (field, bad) in new (string, object)[] { ("requests", 0), ("input_tokens", 999),
            ("cached_tokens", 0), ("unknown_usage", "maybe"), ("requested", "untrusted"), ("reported", 12) })
        {
            var tampered = JsonNode.Parse(json)!;
            tampered["_hermes_dotnet_usage"]![0]!["service_tiers"]![0]![field] = JsonValue.Create(bad);
            Assert.Throws<InvalidDataException>(() => copy.ImportJson(tampered.ToJsonString()));
            Assert.Single(copy.List());
        }
    }
}
