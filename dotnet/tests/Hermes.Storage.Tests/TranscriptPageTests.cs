using System.Text;
using System.Text.Json;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class TranscriptPageTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesHistory-");
    private readonly SessionStore _store;
    private readonly SessionStore _writer;
    private readonly string _id;
    private string Database => Path.Combine(_root.FullName, "conversations.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public TranscriptPageTests()
    {
        _store = new SessionStore(Database, "work");
        _writer = new SessionStore(Database, "work");
        _id = _writer.Create("Task").Id;
    }

    public void Dispose()
    {
        _writer.Dispose();
        _store.Dispose();
        _root.Delete(true);
    }

    private object? Execute(string sql, long sequence = 0)
    {
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$sequence", sequence);
        return command.ExecuteScalar();
    }

    private static void EqualMessages(IEnumerable<ChatMessage> expected, IEnumerable<ChatMessage> actual) =>
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));

    [Fact]
    public void EmptyAndInvalidInputsAreExplicit()
    {
        var empty = Assert.IsType<TranscriptPage>(_store.HistoryPage(_id, token: Token));
        Assert.Equal(_store.Get(_id), empty.Session);
        Assert.Empty(empty.Messages);
        Assert.Equal(0, empty.FirstSequence);
        Assert.Equal(0, empty.LastSequence);
        Assert.Equal(0, empty.PayloadBytes);
        Assert.False(empty.HasNewer || empty.HasOlder || empty.Reset);
        Assert.Empty(empty.PreviewSequences);
        Assert.Empty(empty.LeadingToolArguments);
        Assert.Null(_store.HistoryPage("missing", token: Token));
        Assert.Null(_store.HistoryAround(_id, 0, token: Token));
        Assert.Null(_store.LatestUserMessage(_id));
        Assert.Null(_store.Message(_id, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.Message(_id, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.HistoryAround(_id, -1, token: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.HistoryPage(_id, -1, token: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.HistoryPage(_id, afterSequence: -1, token: Token));
        Assert.Throws<ArgumentException>(() => _store.HistoryPage(_id, 1, 2, token: Token));
        foreach (int limit in new[] { 0, 501 })
            Assert.Throws<ArgumentOutOfRangeException>(() => _store.HistoryPage(_id, limit: limit, token: Token));
        foreach (int size in new[] { 127, 32 * 1024 * 1024 + 1 })
            Assert.Throws<ArgumentOutOfRangeException>(() => _store.HistoryPage(_id, maxBytes: size, token: Token));
        var stopped = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() => _store.HistoryPage(_id, token: stopped));
        Assert.Throws<OperationCanceledException>(() => _store.HistoryAround(_id, 1, token: stopped));
        Assert.Throws<OperationCanceledException>(() => _store.FindMessages(_id, "needle", token: stopped));
    }

    [Fact]
    public void GappedIdsPageChronologicallyAcrossLiveCommitsInBothDirections()
    {
        var sibling = _writer.Create("Sibling");
        for (int i = 0; i < 17; i++)
        {
            _writer.Append(_id, new("user", $"q{i}", Timestamp: DateTimeOffset.UnixEpoch.AddDays(-i)));
            _writer.Append(sibling.Id, new("assistant", "other"));
        }
        var original = _writer.Messages(_id);
        var page = _store.HistoryPage(_id, limit: 3, token: Token)!;
        Assert.True(page.HasOlder);
        Assert.False(page.HasNewer || page.Reset);
        Assert.Equal(original[^3].Sequence, page.FirstSequence);
        Assert.Equal(original[^1].Sequence, page.LastSequence);
        var shown = page.Messages.ToList();
        var cursor = page.LastSequence;
        _writer.AppendBatch(_id, [new("assistant", "new answer"), new("user", "new question"), new("assistant", "last")]);
        int pages = 1;
        while (page.HasOlder && pages++ < 10)
        {
            page = _store.HistoryPage(_id, beforeSequence: page.FirstSequence, limit: 3, token: Token)!;
            Assert.True(page.HasNewer);
            Assert.False(page.Reset);
            Assert.InRange(page.Messages.Count, 1, 3);
            shown.InsertRange(0, page.Messages);
        }
        Assert.False(page.HasOlder);
        EqualMessages(original, shown);
        var delta = _store.HistoryPage(_id, afterSequence: cursor, limit: 2, token: Token)!;
        Assert.True(delta.HasNewer);
        shown.AddRange(delta.Messages);
        delta = _store.HistoryPage(_id, afterSequence: delta.LastSequence, limit: 2, token: Token)!;
        Assert.False(delta.HasNewer);
        shown.AddRange(delta.Messages);
        EqualMessages(_writer.Messages(_id), shown);
        _writer.Rename(_id, "Changed");
        var idle = _store.HistoryPage(_id, afterSequence: delta.LastSequence, token: Token)!;
        Assert.Empty(idle.Messages);
        Assert.False(idle.Reset || idle.HasNewer);
        Assert.Equal(delta.LastSequence, idle.LastSequence);
        Assert.Equal("Changed", idle.Session.Title);
        Assert.Equal(shown.Count, idle.Session.MessageCount);
    }

    [Fact]
    public void ConversationViewUsesTheSameFilterForCountsCursorsAndRows()
    {
        var rows = _writer.AppendBatch(_id, [
            new("system", "local instructions"), new("user", "question"), new("assistant", "first"),
            new("developer", "other instructions"), new("tool", "receipt"), new("unknown", "omitted"),
            new("assistant", "final"), new("system", "suffix")
        ]);
        var newest = _store.HistoryPage(_id, limit: 1, maxBytes: 128, token: Token, conversationOnly: true)!;
        Assert.Equal(4, newest.Session.MessageCount);
        Assert.Equal(rows[6], Assert.Single(newest.Messages));
        _writer.Append(_id, new("user", "appended"));
        var anchored = _store.HistoryPage(_id, beforeSequence: newest.LastSequence, limit: 2, token: Token,
            conversationOnly: true, includeBoundary: true)!;
        Assert.Equal(5, anchored.Session.MessageCount);
        Assert.Equal([rows[4], rows[6]], anchored.Messages);
        Assert.True(anchored.HasOlder && anchored.HasNewer);
        var oldest = _store.HistoryPage(_id, limit: 2, token: Token, oldest: true, conversationOnly: true)!;
        Assert.Equal([rows[1], rows[2]], oldest.Messages);
        Assert.False(oldest.HasOlder);
        foreach (long invalid in new[] { rows[0].Sequence, rows[3].Sequence, rows[5].Sequence, rows[7].Sequence })
        {
            var reset = _store.HistoryPage(_id, afterSequence: invalid, limit: 2, token: Token,
                oldest: true, conversationOnly: true)!;
            Assert.True(reset.Reset);
            Assert.Equal(oldest.Messages, reset.Messages);
        }
        EqualMessages(_writer.Messages(_id), _store.HistoryPage(_id, token: Token)!.Messages);
    }

    [Fact]
    public void CursorsAndExactAnchorsCannotCrossProfilesBranchesOrSessions()
    {
        var own = _writer.Append(_id, new("user", "own"));
        var branch = _writer.Branch(_id);
        var sibling = _writer.Append(branch.Id, new("user", "sibling"));
        using var other = new SessionStore(Database, "other");
        var foreign = other.Create("foreign");
        var secret = other.Append(foreign.Id, new("user", "secret"));
        Assert.Null(_store.HistoryPage(foreign.Id, token: Token));
        Assert.Null(_store.HistoryAround(foreign.Id, secret.Sequence, token: Token));
        Assert.Null(_store.LatestUserMessage(foreign.Id));
        Assert.Null(_store.Message(foreign.Id, secret.Sequence));
        Assert.Empty(_store.FindMessages(foreign.Id, "secret", token: Token));
        foreach (long invalid in new[] { sibling.Sequence, secret.Sequence, long.MaxValue })
        {
            var before = _store.HistoryPage(_id, beforeSequence: invalid, token: Token)!;
            var after = _store.HistoryPage(_id, afterSequence: invalid, token: Token)!;
            Assert.True(before.Reset && after.Reset);
            Assert.Equal(own, Assert.Single(before.Messages));
            Assert.Equal(own, Assert.Single(after.Messages));
            Assert.Null(_store.Message(_id, invalid));
            Assert.Null(_store.HistoryAround(_id, invalid, token: Token));
        }
        Assert.Null(_store.HistoryAround(branch.Id, own.Sequence, token: Token));
        _writer.Delete(_id);
        Assert.Null(_store.HistoryPage(_id, beforeSequence: own.Sequence, token: Token));
        Assert.Null(_store.HistoryAround(_id, own.Sequence, token: Token));
    }

    [Fact]
    public void CompactedOriginalsKeepTheirPositionsAndReplayOnlyRowsCannotBeOpened()
    {
        var rows = _writer.AppendBatch(_id, [new("user", "old"), new("assistant", "answer"), new("user", "next")]);
        _writer.EnsureSystemPrompt(_id, "hidden prefix");
        _writer.Compact(_id, rows[1].Sequence, new("user", "hidden summary"));
        long hidden = (long)Execute("SELECT MAX(id) FROM messages WHERE visible=0")!;
        Assert.Null(_store.Message(_id, hidden));
        Assert.Null(_store.HistoryAround(_id, hidden, token: Token));
        Assert.True(_store.HistoryPage(_id, beforeSequence: hidden, token: Token)!.Reset);
        var page = _store.HistoryAround(_id, rows[1].Sequence, limit: 1, token: Token)!;
        Assert.Equal(rows[1], Assert.Single(page.Messages));
        Assert.True(page.HasOlder && page.HasNewer);
        Assert.Equal(rows[0], Assert.Single(_store.HistoryPage(_id, beforeSequence: page.FirstSequence, token: Token)!.Messages));
        Assert.Equal(rows[2], _store.LatestUserMessage(_id));
        Assert.Equal(rows, _store.Messages(_id));
        Assert.Equal(["hidden prefix", "hidden summary", "next"], _store.ActiveMessages(_id).Select(m => m.Content));
        Execute("DELETE FROM messages WHERE id=$sequence", rows[1].Sequence);
        Assert.True(_store.HistoryPage(_id, afterSequence: rows[1].Sequence, token: Token)!.Reset);
        Assert.Null(_store.HistoryAround(_id, rows[1].Sequence, token: Token));
    }
}
