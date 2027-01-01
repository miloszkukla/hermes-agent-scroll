using System.Text.Json;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class ActivityTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("HermesActivity-");
    private string Database => Path.Combine(_home.FullName, "conversations.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static DateOnly First => new(2026, 12, 31);
    private static DateOnly Last => new(2027, 1, 1);
    private static DateTimeOffset Thursday => new(2027, 1, 1, 2, 0, 0, TimeSpan.FromHours(5));
    private static DateTimeOffset Friday => Thursday.AddHours(3);
    public void Dispose() => _home.Delete(true);

    [Fact]
    public void VisibleMessagesIncludeArchivedChatsButExcludeReplaySummariesAndOtherProfiles()
    {
        using var store = new SessionStore(Database, "one");
        using var other = new SessionStore(Database, "two");
        other.Append(other.Create().Id, new("user", "private", Timestamp: Friday));
        store.Create("unused");
        string first = store.Create("first").Id;
        string last = store.Create("last").Id;
        var rows = store.AppendBatch(first, [
            new("user", "sensitive", Timestamp: Thursday),
            new("assistant", "response", Timestamp: Thursday),
            new("user", "one", Timestamp: Friday),
            new("assistant", "two", Timestamp: Friday)
        ]);
        store.EnsureSystemPrompt(first, "extra");
        store.Compact(first, rows[1].Sequence, new("user", "private summary", Timestamp: Friday));
        store.Append(last, new("user", "other", Timestamp: Friday));
        store.Archive(last, true);
        var report = store.Activity(First, Last, Token);
        Assert.Equal(2, report.Sessions);
        Assert.Equal(5, report.Messages);
        Assert.Equal(3, report.UserMessages);
        Assert.Equal(2, report.AssistantMessages);
        Assert.Equal([new ActivityCount("user", 3), new ActivityCount("assistant", 2)], report.Roles);
        Assert.Equal([new DailyActivity(Last, 3), new DailyActivity(First, 2)], report.Daily);
        Assert.Equal(24, report.Hours.Count);
        Assert.Equal(2, report.Hours[21]);
        Assert.Equal(3, report.Hours[0]);
        Assert.Equal(2, store.Activity(through: First, token: Token).Messages);
        Assert.Equal(3, store.Activity(from: Last, token: Token).Messages);
        Assert.Equal(5, store.Activity(DateOnly.MinValue, DateOnly.MaxValue, Token).Messages);
        Assert.Equal(1, other.Activity(token: Token).Messages);
        Assert.Throws<ArgumentException>(() => store.Activity(Last, First, Token));
        Assert.Throws<OperationCanceledException>(() => store.Activity(token: new(canceled: true)));
    }

    [Fact]
    public void OnlyToolAndSkillNamesSurfaceFromArgumentsAndImportedRolesAreNeutralized()
    {
        using var store = new SessionStore(Database);
        string id = store.Create("private title", model: "private model").Id;
        store.AppendBatch(id, [
            new("user", "private message", Attachments: [new("private", "image/png", "private")]),
            new("assistant", "", [
                new("a", "skill_view", """{"name":"guide","file_path":"private/marker"}"""),
                new("b", "search", """{"query":"private query"}"""),
                new("c", "skill_view", """{"name":"guide"}"""),
                new("d", "skill_view", "not-json"),
                new("e", "private\ncontrol", "private")
            ], Reasoning: "private"),
            new("tool", "private answer", ToolName: "search", IsError: true),
            new("tool", "private answer", ToolName: "skill_view"),
            new("private\nrole", "private", IsError: true)
        ]);
        store.AddUsage(id, 17, 8);
        var activity = store.Activity(token: Token);
        Assert.Equal(5, activity.Messages);
        Assert.Equal(5, activity.ToolCalls);
        Assert.Equal(1, activity.ToolErrors);
        Assert.Equal(new ActivityCount("skill_view", 3), activity.Tools[0]);
        Assert.Equal(new ActivityCount("guide", 2), Assert.Single(activity.Skills));
        Assert.Contains(new ActivityCount("other", 1), activity.Roles);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(activity));
        var limited = store.Activity(token: Token, countsOnly: true);
        Assert.Equal(5, limited.ToolCalls);
        Assert.Empty(limited.Tools);
        Assert.Empty(limited.Skills);
        Assert.Equal(activity.Roles, limited.Roles);
        var usage = store.Usage(countsOnly: true);
        Assert.Equal(store.Usage().Totals, usage.Totals);
        Assert.Empty(usage.Models);
        Assert.Empty(Assert.Single(usage.Sessions).Title);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(usage));
    }

    [Fact]
    public void CountingDoesNotDeserializeAttachmentsOrReadMalformedArgumentsAsLabels()
    {
        using var store = new SessionStore(Database);
        string id = store.Create().Id;
        store.Append(id, new("assistant", "private"));
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        connection.Open();
        using var query = connection.CreateCommand();
        query.CommandText = "UPDATE messages SET attachments='malformed', tool_calls='malformed';";
        query.ExecuteNonQuery();
        Assert.Equal(1, store.Activity(token: Token).Messages);
        Assert.Equal(0, store.Activity(token: Token).ToolCalls);
        store.Append(id, new("assistant", "", [new("x", "skill_view", "broken")]));
        Assert.Empty(store.Activity(token: Token).Skills);
        Assert.Equal(1, store.Activity(token: Token).ToolCalls);
    }
}
