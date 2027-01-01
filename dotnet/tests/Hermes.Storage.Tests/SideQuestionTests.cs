using Hermes.Context;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class SideQuestionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesSide-");
    private string Database => Path.Combine(_root.FullName, "conversations.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Workspace = "/synthetic";
    private readonly SessionStore _store;

    public SideQuestionTests() => _store = new SessionStore(Database);

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        return db;
    }

    [Fact]
    public void SnapshotContainsOnlyVisibleCommittedTextAndPreservesCompactedHistory()
    {
        var route = new SessionRoute("route", "synthetic origin");
        var chat = _store.CreateBound("Side", Workspace, "model", route);
        var image = new ChatAttachment("private.png", "image/png", "YWJjZA==");
        var messages = _store.AppendBatch(chat.Id, [
            new("system", "system marker"), new("developer", "developer marker"),
            new("user", "question" + AttachedContext.Marker + "workspace marker", Attachments: [image]),
            new("assistant", "visible", [new("call", "inspect", "private argument")], Reasoning: "private reasoning"),
            new("tool", "private result", ToolCallId: "call", ToolName: "inspect", Attachments: [image]),
            new("assistant", "reply", Attachments: [image]), new("user", "", Attachments: [image]),
            new("user", "windows\r\n\r\n--- Attached Context ---\r\nlocal file"),
            new("assistant", "interrupted partial", IsError: true),
            new("tool", "interrupted result", ToolCallId: "stale", ToolName: "test", IsError: true)
        ]);
        _store.Compact(chat.Id, messages[5].Sequence, new("user", "hidden summary"));
        _store.SaveDraft(chat.Id, "uncommitted draft");
        _store.EnqueueInput(chat.Id, "held message", [image]);
        var marker = _store.ChangeMarker();
        var result = _store.ReadSideQuestion(chat.Id, token: Token);
        Assert.Equal(marker, _store.ChangeMarker());
        Assert.Equal(route, result.Route);
        Assert.Equal(_store.Get(chat.Id)! with { Draft = "" }, result.Session);
        Assert.Equal(messages[^1].Sequence, result.LastSequence);
        Assert.False(result.Truncated);
        Assert.Equal([
            new ChatMessage("user", "question", Sequence: messages[2].Sequence),
            new ChatMessage("assistant", "visible", Sequence: messages[3].Sequence),
            new ChatMessage("assistant", "reply", Sequence: messages[5].Sequence),
            new ChatMessage("user", "windows", Sequence: messages[7].Sequence)
        ], result.Messages);
        Assert.Throws<NotSupportedException>(() => ((IList<ChatMessage>)result.Messages).Clear());
        Assert.DoesNotContain("question", result.ToString());
        Assert.Equal("uncommitted draft", _store.Get(chat.Id)!.Draft);
        Assert.Single(_store.QueuedInputs(chat.Id));
    }

    [Fact]
    public void ScopeIsExactAndNullWorkspaceDoesNotAuthorizeADifferentWorkspace()
    {
        using var stranger = new SessionStore(Database, "stranger");
        string id = _store.Create(workspace: Workspace, apiManaged: true).Id;
        string local = _store.Create(workspace: Workspace).Id;
        var empty = _store.ReadSideQuestion(local, token: Token);
        Assert.Equal(0, empty.LastSequence);
        Assert.Null(empty.Route);
        Assert.Empty(empty.Messages);
        Assert.False(empty.Truncated);
        Assert.Throws<KeyNotFoundException>(() => stranger.ReadSideQuestion(local, token: Token));
        Assert.Throws<KeyNotFoundException>(() => stranger.ReadSideQuestion(id, true, Workspace, Token));
        Assert.Throws<KeyNotFoundException>(() => _store.ReadSideQuestion(id, token: Token));
        Assert.Throws<KeyNotFoundException>(() => _store.ReadSideQuestion(local, true, Workspace, Token));
        Assert.Throws<KeyNotFoundException>(() => _store.ReadSideQuestion(local, false, "another", Token));
        foreach (var other in new[] { null, "", Workspace.ToUpperInvariant(), Workspace + "/" })
            Assert.Throws<KeyNotFoundException>(() => _store.ReadSideQuestion(id, true, other, Token));
        Assert.True(_store.ReadSideQuestion(id, true, Workspace, Token).Session.ApiManaged);

        string detached = _store.Create(apiManaged: true).Id;
        Assert.Throws<KeyNotFoundException>(() => _store.ReadSideQuestion(detached, true, Workspace, Token));
        Assert.Null(_store.ReadSideQuestion(detached, true, null, Token).Session.Workspace);
        Assert.Throws<OperationCanceledException>(() => _store.ReadSideQuestion(local, token: new(true)));
        Assert.Empty(_store.ReadSideQuestion(local, token: Token).Messages);
    }

    [Fact]
    public void ExcludesMalformedTextAutomaticFramesAndStandaloneAttachmentCarriers()
    {
        string id = _store.Create().Id;
        _store.EnsureSystemPrompt(id, "hidden zero");
        _store.AppendBatch(id, [
            new("user", "safe\r\nwith\ttab"),
            new("user", "[CONTEXT SUMMARY]: internal legacy summary"),
            new("user", StandingGoalPrompt.Start), new("user", "[IMPORTANT: Background process notice]"),
            new("user", "--- Attached Context ---\r\nstandalone attachment"),
            new("assistant", "unsafe\0text"), new("assistant", "\u202eunsafe display"),
            new("assistant", "untrusted receipt", ToolCallId: "receipt"),
            new("user", "invalid utf8")
        ]);
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE messages SET content=CAST(X'666F6FFF' AS TEXT) WHERE content='invalid utf8'";
        Assert.Equal(1, command.ExecuteNonQuery());
        var result = _store.ReadSideQuestion(id, token: Token);
        Assert.True(result.Truncated);
        Assert.Equal("safe\r\nwith\ttab", Assert.Single(result.Messages).Content);
    }

    [Fact]
    public void ReadsAConsistentCommittedHeadAcrossAnExternalWrite()
    {
        var route = new SessionRoute("first", "old origin");
        string id = _store.CreateBound("chat", Workspace, "before", route).Id;
        var initial = _store.Append(id, new("user", "original"));
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE sessions SET model='after' WHERE id=$id;
            UPDATE session_routes SET destination='second',origin='new origin' WHERE session_id=$id;
            INSERT INTO messages(session_id,role,content,timestamp,is_error,active,visible)
            VALUES($id,'assistant','reply',0,0,1,1);
            """;
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
        var first = _store.ReadSideQuestion(id, token: Token);
        tx.Commit();
        var second = _store.ReadSideQuestion(id, token: Token);
        Assert.Equal(route, first.Route);
        Assert.Equal("before", first.Session.Model);
        Assert.Equal(1, first.Session.MessageCount);
        Assert.Equal("original", Assert.Single(first.Messages).Content);
        Assert.Equal(initial.Sequence, first.LastSequence);
        Assert.Equal(new("second", "new origin"), second.Route);
        Assert.Equal("after", second.Session.Model);
        Assert.Equal(2, second.Session.MessageCount);
        Assert.Equal(["original", "reply"], second.Messages.Select(m => m.Content));
        Assert.True(second.LastSequence > first.LastSequence);
        Assert.Equal(second.LastSequence, second.Messages[^1].Sequence);
    }

    [Fact]
    public void WholeRowAndCombinedLimitsAreUtf8ByteBudgetsNotCredentialPrefixes()
    {
        string id = _store.Create().Id;
        string exact = string.Concat(Enumerable.Repeat("🧪", 16384));
        string over = new string('a', 65520) + " token=raw-before-redaction";
        _store.AppendBatch(id, [
            new("user", "older"), new("user", exact), new("assistant", exact),
            new("user", exact), new("assistant", exact), new("user", over)
        ]);
        var result = _store.ReadSideQuestion(id, token: Token);
        Assert.True(result.Truncated);
        Assert.Equal(4, result.Messages.Count);
        Assert.All(result.Messages, row => Assert.Equal(exact, row.Content));
        Assert.True(result.LastSequence > result.Messages[^1].Sequence);
    }

    [Fact]
    public void OnlyTheNewestVisibleWindowIsExamined()
    {
        string id = _store.Create().Id;
        var batch = _store.AppendBatch(id, Enumerable.Range(1, 200)
            .Select(i => new ChatMessage("user", "Question " + i)).ToArray());
        var result = _store.ReadSideQuestion(id, token: Token);
        Assert.True(result.Truncated);
        Assert.Equal(batch.TakeLast(128).Select(m => m.Sequence), result.Messages.Select(m => m.Sequence));
        Assert.Equal("Question 200", result.Messages[^1].Content);
        Assert.Equal(200, result.Session.MessageCount);
        Assert.Equal(batch[^1].Sequence, result.LastSequence);
    }

    [Fact]
    public void OversizeFieldsAreSkippedBeforeManagedAllocationAndNeverParsed()
    {
        string id = _store.Create().Id;
        _store.AppendBatch(id, [new("user", "small"), new("assistant", "large"), new("tool", "receipt")]);
        _ = _store.ReadSideQuestion(id, token: Token);
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE sessions SET draft=CAST(zeroblob(4194304) AS TEXT);
            UPDATE messages SET attachments=CAST(zeroblob(4194304) AS TEXT),
                tool_calls=CAST(zeroblob(4194304) AS TEXT),reasoning=CAST(zeroblob(4194304) AS TEXT) WHERE role='user';
            UPDATE messages SET content=CAST(zeroblob(4194304) AS TEXT) WHERE role<>'user';
            """;
        command.ExecuteNonQuery();
        long start = GC.GetAllocatedBytesForCurrentThread();
        var result = _store.ReadSideQuestion(id, token: Token);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.True(result.Truncated);
        Assert.Equal("small", Assert.Single(result.Messages).Content);
        Assert.Empty(result.Session.Draft);
        Assert.InRange(bytes, 0, 512 * 1024);
    }

    [Fact]
    public void OversizeRouteMetadataIsNeverMistakenForAnUnboundEmptyChat()
    {
        string id = _store.CreateBound("chat", null, "model", new("id", "origin")).Id;
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE session_routes SET destination=CAST(zeroblob(4194304) AS TEXT)";
        command.ExecuteNonQuery();
        Assert.Throws<KeyNotFoundException>(() => _store.ReadSideQuestion(id, token: Token));
    }

    [Fact]
    public void RewindPurgesRemovedMessagesFromEveryLaterSnapshot()
    {
        string id = _store.Create(apiManaged: true).Id;
        var rows = _store.AppendBatch(id, [
            new("user", "kept"), new("assistant", "answer"), new("user", "dropped"), new("assistant", "removed")
        ]);
        var earlier = _store.ReadSideQuestion(id, true, null, Token);
        _store.ApiRewind(id, null, rows[2].Sequence, Guid.NewGuid().ToString("N"));
        var latest = _store.ReadSideQuestion(id, true, null, Token);
        Assert.Equal(rows[3].Sequence, earlier.LastSequence);
        Assert.Equal(rows[1].Sequence, latest.LastSequence);
        Assert.Equal(["kept", "answer"], latest.Messages.Select(row => row.Content));
        Assert.True(_store.TryAddSideUsage(earlier, "model", 12, 3, 1));
        Assert.Equal(2, _store.Messages(id).Count);
        Assert.Equal(new TokenUsage(12, 3, 1), _store.Usage().Totals);
    }

    [Fact]
    public async Task UsageIsOneShotAndFollowsTheOriginalRequestWhileTheParentContinues()
    {
        string id = _store.Create(workspace: Workspace, model: "primary").Id;
        var question = _store.Append(id, new("user", "question"));
        var snapshot = _store.ReadSideQuestion(id, token: Token);
        using var peer = new SessionStore(Database);
        using var stranger = new SessionStore(Database, "other");
        Assert.False(peer.TryAddSideUsage(snapshot, "wrong", 90, 8, 0));
        Assert.False(stranger.TryAddSideUsage(snapshot, "wrong", 90, 8, 0));
        peer.SetModel(id, "new model");
        peer.Append(id, new("assistant", "parent reply"));
        peer.Archive(id, true);
        var original = peer.Get(id)!;
        var charged = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => _store.TryAddSideUsage(snapshot, "billed", 25, 6, 8), Token)));
        Assert.Single(charged, value => value);
        Assert.Equal(question.Sequence, snapshot.LastSequence);
        Assert.Single(snapshot.Messages);
        Assert.Equal(original with { InputTokens = 25, OutputTokens = 6 }, peer.Get(id));
        var report = peer.Usage();
        Assert.Equal(new TokenUsage(25, 6, 8), report.Totals);
        Assert.Equal(1, report.Requests);
        Assert.Equal("billed", Assert.Single(report.Models).Model);
        Assert.Equal("parent reply", peer.Messages(id)[^1].Content);
    }

    [Theory]
    [InlineData("workspace")]
    [InlineData("scope")]
    [InlineData("delete")]
    public void StaleScopeNeverChargesAnotherConversation(string change)
    {
        string id = _store.Create(workspace: Workspace).Id;
        var snapshot = _store.ReadSideQuestion(id, token: Token);
        if (change == "workspace") _store.SetWorkspace(id, null);
        else if (change == "delete") _store.Delete(id);
        else
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "INSERT INTO api_managed(session_id) VALUES($id)";
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }
        _store.Create(workspace: Workspace);
        Assert.False(_store.TryAddSideUsage(snapshot, "model", 12, 3, 1));
        Assert.Equal(0, _store.Usage().Requests);
        Assert.Equal(new TokenUsage(0, 0), _store.Usage().Totals);
    }

    [Fact]
    public void InvalidUsageAndLedgerFailuresCannotPartiallyUpdateCounters()
    {
        string id = _store.Create().Id;
        var snapshot = _store.ReadSideQuestion(id, token: Token);
        Assert.Throws<ArgumentException>(() => _store.TryAddSideUsage(snapshot, " ", 1, 2, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.TryAddSideUsage(snapshot, "model", -1, 2, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.TryAddSideUsage(snapshot, "model", 1, -2, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.TryAddSideUsage(snapshot, "model", 1, 2, -1));
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_charge BEFORE INSERT ON usage_by_day
            BEGIN SELECT RAISE(ABORT,'synthetic'); END
            """;
        command.ExecuteNonQuery();
        Assert.Throws<SqliteException>(() => _store.TryAddSideUsage(snapshot, "model", 12, 3, 1));
        Assert.Equal(0, _store.Usage().Requests);
        Assert.Equal(new TokenUsage(0, 0), _store.Usage().Totals);
    }
}
