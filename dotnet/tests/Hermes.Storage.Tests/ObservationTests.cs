using System.Text.Json;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class ObservationTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("HermesObservation-");
    private readonly SessionStore _writer;
    private readonly SessionStore _reader;
    private string Database => Path.Combine(_home.FullName, "conversations.db");

    public ObservationTests()
    {
        _writer = new SessionStore(Database, "work");
        _reader = new SessionStore(Database, "work");
    }

    public void Dispose()
    {
        _reader.Dispose();
        _writer.Dispose();
        _home.Delete(true);
    }

    private SqliteConnection External()
    {
        var connection = new SqliteConnection($"Data Source={Database};Pooling=False");
        connection.Open();
        return connection;
    }

    [Fact]
    public void FirstReadMatchesFullVisibleHistoryAndAnIdleCursorStillSeesMetadataChanges()
    {
        var session = _writer.Create("Original");
        var empty = Assert.IsType<SessionObservation>(_reader.Observe(session.Id));
        Assert.Equal(session, empty.Session);
        Assert.Empty(empty.Messages);
        Assert.False(empty.Reset);
        Assert.Equal(0, empty.LastSequence);
        var rows = _writer.AppendBatch(session.Id, [
            new("system", "instructions"),
            new("user", "question", Attachments: [new("note.md", "text/plain", "YWJj")]),
            new("assistant", "", [new("call", "inspect", "{}")], Reasoning: "reason"),
            new("tool", "error", ToolCallId: "call", ToolName: "inspect", IsError: true),
            new("assistant", "reply")
        ]);
        var snapshot = _reader.Observe(session.Id)!;
        Assert.False(snapshot.Reset);
        Assert.Equal(rows[^1].Sequence, snapshot.LastSequence);
        Assert.Equal(JsonSerializer.Serialize(_writer.Messages(session.Id)), JsonSerializer.Serialize(snapshot.Messages));
        _writer.Rename(session.Id, "Changed");
        _writer.SetModel(session.Id, "updated");
        _writer.Archive(session.Id, true);
        _writer.Pin(session.Id, true);
        _writer.SaveDraft(session.Id, "Local draft");
        _writer.AddUsage(session.Id, 12, 4);
        using var witness = External();
        using var stamp = witness.CreateCommand();
        stamp.CommandText = "PRAGMA data_version";
        object? before = stamp.ExecuteScalar();
        var idle = _reader.Observe(session.Id, snapshot.LastSequence)!;
        Assert.Equal(before, stamp.ExecuteScalar());
        Assert.False(idle.Reset);
        Assert.Empty(idle.Messages);
        Assert.Equal(snapshot.LastSequence, idle.LastSequence);
        Assert.Equal(_writer.Get(session.Id), idle.Session);
    }

    [Fact]
    public void TailReadDoesNotDeserializeOldToolCallsOrAttachmentsEvenOnTheCursorItself()
    {
        string id = _writer.Create().Id;
        _writer.Append(id, new("user", "earlier"));
        long cursor = _writer.Append(id, new("assistant", "done")).Sequence;
        _writer.Append(_writer.Create().Id, new("user", "a different chat"));
        var latest = _writer.AppendBatch(id, [
            new("user", "later", Attachments: [new("later.md", "text/plain", "dHdv")]),
            new("assistant", "newest", Timestamp: DateTimeOffset.UnixEpoch)
        ]);
        using var connection = External();
        using var poison = connection.CreateCommand();
        poison.CommandText = """
            UPDATE messages SET attachments='broken-json' WHERE id<$cursor;
            UPDATE messages SET tool_calls='broken-json' WHERE id=$cursor;
            """;
        poison.Parameters.AddWithValue("$cursor", cursor);
        poison.ExecuteNonQuery();
        Assert.Throws<JsonException>(() => _reader.Messages(id));
        var delta = _reader.Observe(id, cursor)!;
        Assert.False(delta.Reset);
        Assert.Equal(4, delta.Session.MessageCount);
        Assert.Equal(["later", "newest"], delta.Messages.Select(m => m.Content));
        Assert.Equal("later.md", Assert.Single(delta.Messages[0].Attachments!).Name);
        Assert.Equal(latest[^1].Sequence, delta.LastSequence);
        Assert.Empty(_reader.Observe(id, delta.LastSequence)!.Messages);
    }

    [Fact]
    public void OnlyVisibleCursorsInThisChatAndProfileCanContinue()
    {
        using var other = new SessionStore(Database, "other");
        var privateId = other.Create("Private").Id;
        var foreign = other.Append(privateId, new("user", "foreign"));
        var sibling = _writer.Append(_writer.Create().Id, new("user", "sibling"));
        string id = _writer.Create().Id;
        var own = _writer.Append(id, new("user", "own"));
        Assert.Null(_reader.Observe(privateId, foreign.Sequence));
        Assert.Null(_reader.Observe("missing", foreign.Sequence));
        Assert.Throws<ArgumentOutOfRangeException>(() => _reader.Observe(id, -1));
        foreach (long invalid in new[] { sibling.Sequence, foreign.Sequence, long.MaxValue })
        {
            var reset = _reader.Observe(id, invalid)!;
            Assert.True(reset.Reset);
            Assert.Equal(own, Assert.Single(reset.Messages));
            Assert.Equal(own.Sequence, reset.LastSequence);
        }
        var branch = _writer.Branch(id);
        var fork = _reader.Observe(branch.Id, own.Sequence)!;
        Assert.True(fork.Reset);
        Assert.Equal("own", Assert.Single(fork.Messages).Content);
        Assert.NotEqual(own.Sequence, fork.LastSequence);
        _writer.Delete(id);
        Assert.Null(_reader.Observe(id, own.Sequence));
    }

    [Fact]
    public void CompactionKeepsVisibleAnchorsAndHiddenReplayRowsNeverBecomeCursors()
    {
        string id = _writer.Create().Id;
        var rows = _writer.AppendBatch(id, [new("user", "first"), new("assistant", "answer")]);
        _writer.EnsureSystemPrompt(id, "hidden prefix");
        _writer.Compact(id, rows[1].Sequence, new("user", "hidden summary"));
        using var connection = External();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT MAX(id) FROM messages WHERE visible=0";
        long hidden = (long)command.ExecuteScalar()!;
        var next = _writer.Append(id, new("user", "next"));
        var delta = _reader.Observe(id, rows[1].Sequence)!;
        Assert.False(delta.Reset);
        Assert.Equal(next, Assert.Single(delta.Messages));
        var reset = _reader.Observe(id, hidden)!;
        Assert.True(reset.Reset);
        Assert.Equal(["first", "answer", "next"], reset.Messages.Select(m => m.Content));
        Assert.Equal(next.Sequence, reset.LastSequence);
    }

    [Fact]
    public void RemovedCursorResetsEvenAfterTheChatHasGrownPastItsOldTail()
    {
        string id = _writer.Create().Id;
        var first = _writer.Append(id, new("user", "first"));
        var gone = _writer.Append(id, new("assistant", "gone"));
        using var connection = External();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM messages WHERE id=$gone";
        command.Parameters.AddWithValue("$gone", gone.Sequence);
        command.ExecuteNonQuery();
        var newer = _writer.Append(id, new("assistant", "replacement"));
        var reset = _reader.Observe(id, gone.Sequence)!;
        Assert.True(reset.Reset);
        Assert.Equal([first, newer], reset.Messages);
        Assert.Equal(newer.Sequence, reset.LastSequence);
        command.CommandText = "DELETE FROM messages";
        command.Parameters.Clear();
        command.ExecuteNonQuery();
        var empty = _reader.Observe(id, newer.Sequence)!;
        Assert.True(empty.Reset);
        Assert.Empty(empty.Messages);
        Assert.Equal(0, empty.LastSequence);
    }

    [Fact]
    public async Task ConcurrentCommitsNeverSplitBatchesOrReturnMetadataFromAnotherSnapshot()
    {
        string id = _writer.Create().Id;
        const int batches = 30;
        var writing = Task.Run(() =>
        {
            for (int i = 0; i < batches; i++)
                _writer.AppendBatch(id, [new("user", $"q{i}"), new("assistant", $"a{i}")]);
        }, TestContext.Current.CancellationToken);

        var transcript = new List<ChatMessage>();
        long cursor = 0;
        void Observe()
        {
            var delta = _reader.Observe(id, cursor)!;
            Assert.False(delta.Reset);
            Assert.Equal(0, delta.Messages.Count % 2);
            transcript.AddRange(delta.Messages);
            Assert.Equal(transcript.Count, delta.Session.MessageCount);
            cursor = delta.LastSequence;
        }

        for (int i = 0; i < batches && !writing.IsCompleted; i++)
        {
            Observe();
            await Task.Yield();
        }
        await writing;
        Observe();
        Assert.Equal(batches * 2, transcript.Count);
        Assert.Equal(_writer.Messages(id), transcript);
        Assert.Equal(transcript[^1].Sequence, cursor);
    }
}
