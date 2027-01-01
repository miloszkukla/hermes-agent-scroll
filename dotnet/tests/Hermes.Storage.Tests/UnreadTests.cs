using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class UnreadTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("HermesUnread-");
    private string Database => Path.Combine(_home.FullName, "conversations.db");
    private SessionStore Open(string profile = "work") => new(Database, profile);
    public void Dispose() => _home.Delete(true);

    private void Sql(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={Database};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void OnlyNewSuccessfulAssistantAnswersCreateMarkersAndReadingDoesNotTouchTheChat()
    {
        using var store = Open();
        var id = store.Create("An example").Id;
        store.AppendBatch(id, [
            new("system", "instructions"), new("user", "question"),
            new("assistant", "planning", [new("call", "inspect", "{}")]),
            new("tool", "output", ToolCallId: "call", ToolName: "inspect"),
            new("assistant", " ", Reasoning: "analysis"), new("assistant", "partial", IsError: true)
        ]);
        Assert.Null(store.UnreadCompletion(id));
        var answer = store.Append(id, new("assistant", "visible answer"));
        store.Append(id, new("user", "another prompt"));
        store.Append(id, new("assistant", "interrupted", IsError: true));
        store.Pin(id, true);
        store.SaveDraft(id, "typing");
        var before = store.Get(id);
        var row = Assert.Single(store.Browse());
        Assert.Equal(answer.Sequence, row.UnreadSequence);
        Assert.Equal(answer.Sequence, Assert.Single(store.Browse("visible answer")).UnreadSequence);
        Assert.DoesNotContain("UnreadSequence", JsonSerializer.Serialize(row));
        Assert.False(store.MarkCompletionRead(id, answer.Sequence + 1));
        Assert.True(store.MarkCompletionRead(id, answer.Sequence));
        Assert.False(store.MarkCompletionRead(id, answer.Sequence));
        Assert.Null(Assert.Single(store.Browse()).UnreadSequence);
        Assert.Equal(before, store.Get(id));
    }

    [Fact]
    public void ANewerReplyWinsOverAStaleSidebarAndProfileReviewEvenWithIdenticalTextAndTime()
    {
        using var reader = Open();
        using var writer = Open();
        var id = writer.Create("Ongoing").Id;
        var first = writer.Append(id, new("assistant", "answer"));
        string archived = writer.Create("Archived").Id;
        writer.Append(archived, new("assistant", "another answer"));
        writer.Archive(archived, true);
        writer.Append(archived, new("assistant", "an archived answer"));
        Assert.Null(Assert.Single(reader.Browse(archived: true)).UnreadSequence);
        writer.Archive(archived, false);
        Assert.Null(reader.UnreadCompletion(archived));
        string hidden = writer.Create("Pinned").Id;
        writer.Append(hidden, new("assistant", "pinned reply"));
        writer.Pin(hidden, true);
        string deleted = writer.Create("Removed").Id;
        writer.Append(deleted, new("assistant", "gone"));
        var review = reader.ReviewUnread();
        Assert.Equal(3, review.Count);
        Assert.Throws<InvalidOperationException>(() => writer.MarkAllRead(review));
        var marker = reader.ChangeMarker();
        var next = writer.Append(id, first);
        writer.Delete(deleted);
        var fresh = writer.Create().Id;
        var created = writer.Append(fresh, new("assistant", "brand new"));
        Assert.NotEqual(marker, reader.ChangeMarker());
        Assert.NotEqual(first.Sequence, next.Sequence);
        Assert.False(reader.MarkCompletionRead(id, first.Sequence));
        Assert.False(reader.MarkCompletionRead(id, created.Sequence));
        Assert.Equal(1, reader.MarkAllRead(review));
        Assert.Equal(0, reader.MarkAllRead(review));
        Assert.Null(writer.UnreadCompletion(archived));
        Assert.Null(writer.UnreadCompletion(hidden));
        Assert.Equal(next.Sequence, reader.UnreadCompletion(id));
        Assert.Equal(created.Sequence, reader.UnreadCompletion(fresh));
        Assert.Equal(2, reader.ReviewUnread().Count);
    }

    [Fact]
    public void SharedAndForeignChatsAreExcludedFromBothLookupsAndWrites()
    {
        using var store = Open();
        using var foreign = Open("other");
        var id = foreign.Create().Id;
        var reply = foreign.Append(id, new("assistant", "private"));
        var shared = store.Create(apiManaged: true).Id;
        var api = store.Append(shared, new("assistant", "shared"));
        Assert.Null(store.UnreadCompletion(id));
        Assert.Null(store.UnreadCompletion(shared));
        Assert.Null(Assert.Single(store.Browse()).UnreadSequence);
        Assert.False(store.MarkCompletionRead(id, reply.Sequence));
        Assert.False(store.MarkCompletionRead(shared, api.Sequence));
        Assert.Equal(0, store.ReviewUnread().Count);
        Assert.Equal(reply.Sequence, foreign.UnreadCompletion(id));
        Sql($"INSERT INTO api_managed(session_id) VALUES('{id}')");
        Assert.Null(foreign.UnreadCompletion(id));
        Sql($"DELETE FROM api_managed WHERE session_id='{id}'");
        Assert.Null(foreign.UnreadCompletion(id));
    }

    [Fact]
    public void CrashSafeBaselineAndReadStateSurviveReopensAndOlderProfilesStartRead()
    {
        string id;
        long answer;
        using (var original = Open())
        {
            id = original.Create().Id;
            original.Append(id, new("assistant", "old reply"));
        }
        Sql("DROP TRIGGER drop_archived_completion; DROP TRIGGER drop_shared_completion; DROP TABLE unread_completions;");
        using (var upgraded = Open())
        {
            Assert.Null(upgraded.UnreadCompletion(id));
            Assert.Equal("old reply", Assert.Single(upgraded.Messages(id)).Content);
            answer = upgraded.Append(id, new("assistant", "new reply")).Sequence;
        }
        using (var reader = Open())
        {
            Assert.Equal(answer, reader.UnreadCompletion(id));
            Assert.True(reader.MarkCompletionRead(id, answer));
        }
        using var reopened = Open();
        Assert.Null(reopened.UnreadCompletion(id));
        Assert.Equal(2, reopened.Messages(id).Count);
    }

    [Fact]
    public void RollbackLeavesNoMarkerAndCopiesDoNotCarryTheSourceMarker()
    {
        using var store = Open();
        string id = store.Create().Id;
        store.Append(id, new("user", "ask"));
        Sql("CREATE TRIGGER reject_marker BEFORE INSERT ON unread_completions BEGIN SELECT RAISE(ABORT,'test'); END");
        Assert.Throws<SqliteException>(() => store.Append(id, new("assistant", "uncommitted")));
        Assert.Single(store.Messages(id));
        Assert.Null(store.UnreadCompletion(id));
        Sql("DROP TRIGGER reject_marker");
        var answer = store.Append(id, new("assistant", "committed"));
        store.Compact(id, answer.Sequence, new("user", "hidden summary"));
        store.Append(id, new("user", "next"));
        var branch = store.Branch(id);
        var rewind = store.BranchBefore(store.SelectPrompt(id, -1, TestContext.Current.CancellationToken));
        var imported = store.ImportJson(store.ExportJson(id));
        Assert.Null(store.UnreadCompletion(branch.Id));
        Assert.Null(store.UnreadCompletion(rewind.Id));
        Assert.Null(store.UnreadCompletion(imported.Id));
        Assert.Equal(answer.Sequence, store.UnreadCompletion(id));
        Assert.Equal(1, store.ReviewUnread().Count);
        store.Delete(id);
        Assert.Equal(0, store.ReviewUnread().Count);
        Sql("CREATE TABLE counts(n INTEGER CHECK(n=0)); INSERT INTO counts SELECT COUNT(*) FROM unread_completions;");
    }
}
