using System.Text.Json.Nodes;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class UsageTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-usage-");
    private string Database => Path.Join(_home.FullName, "conversations.db");
    private static readonly DateOnly First = new(2026, 12, 31);
    private static readonly DateOnly Second = First.AddDays(1);
    private static readonly DateTimeOffset Thursday = new(2027, 1, 1, 1, 30, 0, TimeSpan.FromHours(5));
    private static readonly DateTimeOffset Friday = new(2026, 12, 31, 23, 30, 0, TimeSpan.FromHours(-3));

    public void Dispose() => _home.Delete(true);

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    [Fact]
    public void Reports_use_utc_capture_the_actual_model_and_count_each_recorded_call_once()
    {
        using var store = new SessionStore(Database);
        string id = store.Create("First", model: "alpha").Id;
        string archived = store.Create("Archive").Id;
        store.Create("Empty");
        store.AddUsage(id, 10, 5, cachedTokens: 7, timestamp: Thursday);
        store.AddUsage(id, 20, 2, cachedTokens: 2, timestamp: Thursday);
        store.SetModel(id, "beta");
        store.AddUsage(id, 80, 10, timestamp: Friday);
        store.AddUsage(id, 4, 6, model: "subagent", timestamp: Friday);
        store.AddUsage(archived, 4, 3, timestamp: Friday);
        store.Archive(archived, true);
        store.Rename(id, "Renamed");

        var report = store.Usage();
        Assert.Equal(3, report.SessionCount);
        Assert.Equal(new TokenUsage(118, 26, 9), report.Totals);
        Assert.Equal(new TokenUsage(0, 0), report.Undated);
        Assert.Equal(5, report.Requests);
        Assert.Equal([new DailyUsage(Second, new(88, 19), 3), new DailyUsage(First, new(30, 7, 9), 2)], report.Daily);
        Assert.Equal([
            new ModelUsage("beta", new(80, 10), 1),
            new ModelUsage("alpha", new(30, 7, 9), 2),
            new ModelUsage("subagent", new(4, 6), 1),
            new ModelUsage(null, new(4, 3), 1)
        ], report.Models);
        Assert.Equal(new SessionUsage(id, "Renamed", false, new(114, 23, 9), 4), report.Sessions[0]);
        Assert.Equal(new SessionUsage(archived, "Archive", true, new(4, 3), 1), report.Sessions[1]);
        Assert.Equal(new TokenUsage(0, 0), report.Sessions[2].Totals);
        Assert.Equal(114, store.Get(id)!.InputTokens);
        Assert.Equal(23, store.Get(id)!.OutputTokens);
        var branch = store.Branch(id);
        var after = store.Usage();
        Assert.Equal(report.Totals, after.Totals);
        Assert.Equal(0, Assert.Single(after.Sessions, s => s.Id == branch.Id).Requests);
    }

    [Fact]
    public void Inclusive_date_bounds_only_count_chats_with_reported_usage_in_range()
    {
        using var store = new SessionStore(Database);
        string one = store.Create("Earlier").Id;
        string two = store.Create("Later").Id;
        store.Create("No requests");
        store.AddUsage(one, 12, 30, timestamp: Thursday);
        store.AddUsage(two, 4, 8, timestamp: Friday);
        var firstOnly = store.Usage(First, First);
        Assert.Equal(one, Assert.Single(firstOnly.Sessions).Id);
        Assert.Equal(new TokenUsage(12, 30), firstOnly.Totals);
        Assert.Equal(firstOnly.Totals, store.Usage(through: First).Totals);
        Assert.Equal(two, Assert.Single(store.Usage(from: Second).Sessions).Id);
        Assert.Equal(new TokenUsage(16, 38), store.Usage(First, Second).Totals);
        var empty = store.Usage(Second.AddDays(1));
        Assert.Empty(empty.Daily);
        Assert.Empty(empty.Models);
        Assert.Empty(empty.Sessions);
        Assert.Equal(new TokenUsage(0, 0), empty.Totals);
        Assert.Throws<ArgumentException>(() => store.Usage(Second, First));
    }

    [Fact]
    public void Reopening_a_pre_analytics_database_keeps_lifetime_counters_without_inventing_dates_or_models()
    {
        string id;
        using (var store = new SessionStore(Database))
        {
            id = store.Create("Old session", model: "current").Id;
            store.Append(id, new("user", "original transcript"));
            store.AddUsage(id, 19, 3, timestamp: Thursday);
        }
        // Recreate the original native schema, which had only per-session totals.
        using (var connection = Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DROP TABLE usage_by_day; DROP TABLE review_progress;";
            command.ExecuteNonQuery();
        }

        using (var upgraded = new SessionStore(Database))
        {
            var profile = upgraded.Usage();
            Assert.Equal(new TokenUsage(19, 3), profile.Totals);
            Assert.Equal(profile.Totals, profile.Undated);
            Assert.Equal(0, profile.Requests);
            Assert.Empty(profile.Daily);
            Assert.Equal(new ModelUsage(null, profile.Totals, 0), Assert.Single(profile.Models));
            Assert.Equal("original transcript", Assert.Single(upgraded.Messages(id)).Content);
            upgraded.AddUsage(id, 6, 7, cachedTokens: 2, timestamp: Friday);
        }
        using var reopened = new SessionStore(Database);
        var all = reopened.Usage();
        Assert.Equal(new TokenUsage(25, 10, 2), all.Totals);
        Assert.Equal(new TokenUsage(19, 3), all.Undated);
        Assert.Equal(new DailyUsage(Second, new(6, 7, 2), 1), Assert.Single(all.Daily));
        Assert.Equal(1, all.Requests);
        var filtered = reopened.Usage(First, Second);
        Assert.Equal(all.Undated, filtered.Undated);
        Assert.Equal(new TokenUsage(6, 7, 2), filtered.Totals);
        Assert.Equal(new ModelUsage("current", filtered.Totals, 1), Assert.Single(filtered.Models));
    }

    [Fact]
    public void Native_snapshot_preserves_detail_and_unattributed_totals_without_double_counting()
    {
        using var store = new SessionStore(Database);
        var legacy = store.ImportJson("""
            {"id":"old","title":"Imported","model":"historical","input_tokens":8,"output_tokens":7,"messages":[]}
            """);
        store.AddUsage(legacy.Id, 11, 12, "first", 3, Thursday);
        store.AddUsage(legacy.Id, 3, 2, "first", 1, Thursday);
        store.AddUsage(legacy.Id, 4, 5, "second", 0, Friday);
        store.AddUsage(legacy.Id, 0, 0, "", 0, Friday);
        string snapshot = store.ExportJson(legacy.Id);
        using var copy = new SessionStore(":memory:");
        var restored = copy.ImportJson(snapshot);
        var before = store.Usage();
        var after = copy.Usage();
        Assert.Equal(new TokenUsage(26, 26, 4), after.Totals);
        Assert.Equal(new TokenUsage(8, 7), after.Undated);
        Assert.Equal(4, after.Requests);
        Assert.Equal(before.Daily, after.Daily);
        Assert.Equal(before.Models, after.Models);
        Assert.Equal(new SessionUsage(restored.Id, "Imported", false, after.Totals, 4), Assert.Single(after.Sessions));

        var invalid = JsonNode.Parse(snapshot)!;
        invalid["_hermes_dotnet_usage"]![0]!["input_tokens"] = 100;
        Assert.Throws<InvalidDataException>(() => copy.ImportJson(invalid.ToJsonString()));
        Assert.Single(copy.List());
        Assert.Equal(after.Totals, copy.Usage().Totals);
    }

    [Fact]
    public void Profile_isolation_and_deletion_apply_to_every_breakdown()
    {
        using var first = new SessionStore(Database, "one");
        using var second = new SessionStore(Database, "two");
        var chat = first.Create("Secret project", model: "private");
        first.AddUsage(chat.Id, 4, 7, timestamp: Friday);
        Assert.Throws<KeyNotFoundException>(() => second.AddUsage(chat.Id, 1, 1));
        Assert.Empty(second.Usage().Daily);
        Assert.Empty(second.Usage().Sessions);
        var other = second.Create();
        second.AddUsage(other.Id, 1, 3, timestamp: Thursday);
        first.Delete(chat.Id);
        Assert.Empty(first.Usage().Models);
        Assert.Equal(new TokenUsage(1, 3), second.Usage().Totals);

        using var db = Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT DISTINCT session_id FROM usage_by_day";
        Assert.Equal(other.Id, query.ExecuteScalar());
    }

    [Fact]
    public void A_failed_detail_write_rolls_back_the_lifetime_counters()
    {
        using var store = new SessionStore(Database);
        string id = store.Create().Id;
        store.AddUsage(id, 2, 1, timestamp: Friday);
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_update BEFORE UPDATE ON usage_by_day BEGIN SELECT RAISE(ABORT,'test failure'); END;
            """;
        command.ExecuteNonQuery();
        Assert.Throws<SqliteException>(() => store.AddUsage(id, 8, 3, timestamp: Friday));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.AddUsage(id, 1, 1, cachedTokens: -1));
        Assert.Equal(2, store.Get(id)!.InputTokens);
        Assert.Equal(new TokenUsage(2, 1), store.Usage().Totals);
        Assert.Equal(1, store.Usage().Requests);
    }

    [Fact]
    public void Review_anchors_advance_independently_survive_compaction_and_remain_scoped_to_the_chat()
    {
        using var one = new SessionStore(Database);
        using var two = new SessionStore(Database);
        using var other = new SessionStore(Database, "outside");
        string id = one.Create().Id;
        var rows = one.AppendBatch(id, [
            new("user", "first"),
            new("assistant", "", [new("call", "read_file", "{}")]),
            new("tool", "content", ToolCallId: "call"),
            new("assistant", "result"),
            new("user", "next"),
            new("assistant", "final")
        ]);
        long earlier = rows[3].Sequence, later = rows[5].Sequence;
        Assert.Equal((0L, 0L), one.ReviewProgress(id));
        one.SaveReviewProgress(id, earlier, earlier);
        two.SaveReviewProgress(id, later, 0);
        one.SaveReviewProgress(id, earlier, later);
        Assert.Equal((later, later), two.ReviewProgress(id));
        one.Compact(id, earlier, new("user", "summary"));
        one.SaveReviewProgress(id, earlier, 0);
        Assert.Equal((later, later), one.ReviewProgress(id));
        string branch = one.Branch(id).Id;
        Assert.Equal((0L, 0L), one.ReviewProgress(branch));
        Assert.Throws<ArgumentException>(() => one.SaveReviewProgress(branch, later, 0));
        Assert.Throws<ArgumentException>(() => one.SaveReviewProgress(id, 0, rows[1].Sequence));
        Assert.Throws<ArgumentOutOfRangeException>(() => one.SaveReviewProgress(id, -1, 0));
        Assert.Throws<KeyNotFoundException>(() => other.ReviewProgress(id));
        Assert.Throws<KeyNotFoundException>(() => other.SaveReviewProgress(id, earlier, 0));
        one.Delete(id);
        Assert.Throws<KeyNotFoundException>(() => two.ReviewProgress(id));
        using var db = Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM review_progress";
        Assert.Equal(0L, query.ExecuteScalar());
    }
}
