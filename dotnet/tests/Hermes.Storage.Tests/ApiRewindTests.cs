using Hermes.Context;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class ApiRewindTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesApiRewind-");
    private readonly SessionStore _store;
    private readonly string _id;
    private readonly string _operation = Guid.NewGuid().ToString("N");
    private const string Workspace = "/api";
    private string Database => Path.Combine(_root.FullName, "conversations.db");

    public ApiRewindTests()
    {
        _store = new SessionStore(Database, "work");
        _id = _store.Create("Api", Workspace, "model", apiManaged: true).Id;
    }

    public void Dispose()
    {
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

    private ApiRewindReceipt Rewind(long target) => _store.ApiRewind(_id, Workspace, target, _operation);

    [Fact]
    public void ReceiptAndAuditSurviveRestartButCannotBeReplayedSearchedExportedOrBranched()
    {
        var messages = _store.AppendBatch(_id, [
            new("system", "base"), new("user", "first"), new("assistant", "kept answer"),
            new("user", "  removed question 👋 \n"), new("assistant", "", [new("call", "receipt", "{}")], Reasoning: "note"),
            new("tool", "receipt document", ToolCallId: "call", ToolName: "receipt", Attachments: [new("data", "image/png", "Zm9v")]),
            new("assistant", "removed answer"), new("user", "later question"), new("assistant", "later answer")
        ]);
        _store.AddUsage(_id, 12, 8);
        var target = messages[3].Sequence;
        Assert.Null(_store.ApiRewindResult(_id, Workspace, _operation));
        Assert.Single(_store.Search("removed question"));
        var receipt = Rewind(target);
        Assert.Equal(new(target, messages[3].Content, 6, messages[2].Sequence), receipt);
        Assert.DoesNotContain("removed", receipt.ToString());
        Assert.Equal(messages.Take(3), _store.Messages(_id));
        Assert.Equal(messages.Take(3), _store.ActiveMessages(_id));
        Assert.Equal(12, _store.Get(_id)!.InputTokens);
        Assert.Equal(8, _store.Get(_id)!.OutputTokens);
        Assert.True(_store.Observe(_id, messages[^1].Sequence)!.Reset);
        Assert.Empty(_store.Search("removed question"));
        Assert.Empty(_store.Browse("receipt document"));
        Assert.Null(_store.Message(_id, target));
        Assert.Null(_store.LatestToolSnapshot(_id, "document", (_, _) => "unexpected"));
        Assert.DoesNotContain("removed question", _store.ExportJson(_id));
        Assert.DoesNotContain("later answer", _store.ExportMarkdown(_id));
        Assert.Equal(6L, Execute("SELECT count(*) FROM api_rewind_messages"));
        Assert.Equal("note", Execute("SELECT reasoning FROM api_rewind_messages WHERE id=$sequence", messages[4].Sequence));
        Assert.Equal("call", Execute("SELECT json_extract(tool_calls,'$[0].Id') FROM api_rewind_messages WHERE id=$sequence",
            messages[4].Sequence));
        Assert.Equal("Zm9v", Execute("SELECT json_extract(attachments,'$[0].DataBase64') FROM api_rewind_messages WHERE id=$sequence",
            messages[5].Sequence));

        using var restarted = new SessionStore(Database, "work");
        Assert.Equal(receipt, restarted.ApiRewindResult(_id, Workspace, _operation));
        var later = restarted.Append(_id, new("user", "replacement"));
        Assert.True(later.Sequence > messages[^1].Sequence);
        Assert.Equal(receipt, restarted.ApiRewind(_id, Workspace, target, _operation.ToUpperInvariant()));
        Assert.Throws<InvalidOperationException>(() => Rewind(later.Sequence));
        Assert.Equal(later, _store.LatestUserMessage(_id));
        restarted.Compact(_id, messages[2].Sequence, new("user", "summary"), messages[0].Sequence);
        var child = restarted.Branch(_id, apiManaged: true);
        Assert.Equal(["base", "first", "kept answer", "replacement"], restarted.Messages(child.Id).Select(x => x.Content));
        Assert.Null(restarted.ApiRewindResult(child.Id, Workspace, _operation));
        _store.Delete(_id);
        Assert.Equal(0L, Execute("SELECT count(*) FROM api_rewind_messages"));
        Assert.Equal(0L, Execute("SELECT count(*) FROM api_rewinds"));
        Assert.Throws<KeyNotFoundException>(() => restarted.ApiRewindResult(_id, Workspace, _operation));
    }

    [Fact]
    public void RewindNeverRemovesAnEarlierSummaryOrChangesExistingChildBranches()
    {
        var messages = _store.AppendBatch(_id, [
            new("user", "original"), new("assistant", "first"), new("user", "new"), new("assistant", "reply")
        ]);
        var child = _store.Branch(_id, apiManaged: true);
        _store.EnsureSystemPrompt(_id, "hidden zero");
        Assert.Equal(0, _store.ApiRewindBoundary(_id, Workspace));
        _store.Compact(_id, messages[1].Sequence, new("user", "kept summary"));
        Assert.Equal(messages[1].Sequence, _store.ApiRewindBoundary(_id, Workspace));
        Assert.Throws<InvalidOperationException>(() => Rewind(messages[0].Sequence));
        var receipt = Rewind(messages[2].Sequence);
        Assert.Equal(messages[1].Sequence, receipt.NewHeadId);
        Assert.Equal(["hidden zero", "kept summary"], _store.ActiveMessages(_id).Select(x => x.Content));
        Assert.Equal(["original", "first"], _store.Messages(_id).Select(x => x.Content));
        Assert.Equal(messages.Select(x => x.Content), _store.Messages(child.Id).Select(x => x.Content));
        Assert.Equal(2L, Execute("SELECT count(*) FROM api_rewind_messages"));
        _store.Archive(_id, true);
        Assert.Equal(messages[1].Sequence, _store.ApiRewindBoundary(_id, Workspace));
    }

    [Fact]
    public void FailedAuditOrDeletionLeavesNoReceiptAndTheExactTranscriptIntact()
    {
        var messages = _store.AppendBatch(_id, [new("user", "original question"), new("assistant", "answer")]);
        foreach (var target in new[] { "INSERT ON api_rewind_messages", "DELETE ON messages" })
        {
            Execute($"CREATE TRIGGER reject_operation BEFORE {target} BEGIN SELECT RAISE(ABORT,'synthetic'); END");
            Assert.Throws<SqliteException>(() => Rewind(messages[0].Sequence));
            Assert.Null(_store.ApiRewindResult(_id, Workspace, _operation));
            Assert.Equal(0L, Execute("SELECT count(*) FROM api_rewind_messages"));
            Assert.Equal(0L, Execute("SELECT count(*) FROM api_rewinds"));
            Assert.Equal(messages, _store.Messages(_id));
            Assert.Single(_store.Search("original question"));
            Execute("DROP TRIGGER reject_operation");
        }
        Assert.Null(Rewind(messages[0].Sequence).NewHeadId);
    }

    [Fact]
    public async Task ConcurrentDuplicateOperationsOnlyArchiveTheSuffixOnce()
    {
        var rows = _store.AppendBatch(_id, [new("user", "question"), new("assistant", "reply")]);
        using var other = new SessionStore(Database, "work");
        var both = await Task.WhenAll(new[] { _store, other }.Select(store => Task.Run(
            () => store.ApiRewind(_id, Workspace, rows[0].Sequence, _operation), TestContext.Current.CancellationToken)));
        Assert.Equal(both[0], both[1]);
        Assert.Equal(1L, Execute("SELECT count(*) FROM api_rewinds"));
        Assert.Equal(2L, Execute("SELECT count(*) FROM api_rewind_messages"));
        Assert.Empty(_store.Messages(_id));
    }

    [Fact]
    public void ProfileWorkspaceAndApiMarkerAreCheckedEvenWhenReadingAnExistingReceipt()
    {
        var row = _store.Append(_id, new("user", "private API payload"));
        var nonApi = _store.Create("Local", Workspace);
        var privateRow = _store.Append(nonApi.Id, new("user", "private"));
        using var foreign = new SessionStore(Database, "foreign");
        Assert.Throws<KeyNotFoundException>(() => foreign.ApiRewindBoundary(_id, Workspace));
        Assert.Throws<KeyNotFoundException>(() => _store.ApiRewindBoundary(nonApi.Id, Workspace));
        Assert.Throws<KeyNotFoundException>(() => _store.ApiRewindBoundary(_id, null));
        Assert.Throws<KeyNotFoundException>(() => foreign.ApiRewind(_id, Workspace, row.Sequence, _operation));
        Assert.Throws<KeyNotFoundException>(() => _store.ApiRewind(nonApi.Id, Workspace, privateRow.Sequence, _operation));
        Assert.Throws<InvalidOperationException>(() => Rewind(privateRow.Sequence));
        Assert.Throws<KeyNotFoundException>(() => _store.ApiRewind(_id, null, row.Sequence, _operation));
        Assert.Throws<ArgumentOutOfRangeException>(() => Rewind(0));
        Assert.Throws<ArgumentException>(() => _store.ApiRewind(_id, Workspace, row.Sequence, "bad nonce"));
        var receipt = Rewind(row.Sequence);
        Assert.Equal(row.Content, receipt.Content);
        Assert.Throws<KeyNotFoundException>(() => foreign.ApiRewindResult(_id, Workspace, _operation));
        Assert.Throws<KeyNotFoundException>(() => _store.ApiRewindResult(nonApi.Id, Workspace, _operation));
        Assert.Throws<KeyNotFoundException>(() => _store.ApiRewindResult(_id, "/different", _operation));
        _store.Archive(_id, true);
        Assert.Throws<KeyNotFoundException>(() => _store.ApiRewindResult(_id, Workspace, _operation));
        Assert.Throws<KeyNotFoundException>(() => Rewind(row.Sequence));
    }

    [Fact]
    public void OnlyPlainBoundedHumanPromptsAreEligibleForGatewayRewind()
    {
        var rows = _store.AppendBatch(_id, [
            new("system", "internal"), new("assistant", "previous reply"), new("user", "    "),
            new("user", StandingGoalPrompt.Wakeup + "3]"), new("user", StandingGoalPrompt.Start),
            new("user", "ask" + AttachedContext.Marker + "snapshot"),
            new("user", "image", Attachments: [new("photo", "image/png", "eA==")]),
            new("user", "[CONTEXT SUMMARY]: draft"), new("user", "bad", IsError: true),
            new("user", new string('x', 1_048_577)), new("user", new string('界', 1_048_576))
        ]);
        foreach (var message in rows.SkipLast(1))
            Assert.Throws<InvalidOperationException>(() => Rewind(message.Sequence));
        Assert.Equal(rows.Count, _store.Get(_id)!.MessageCount);
        Assert.Equal(rows[^1].Content, Rewind(rows[^1].Sequence).Content);
    }

    [Fact]
    public void CannotCrossASummaryOrAnIncompleteToolBatch()
    {
        var rows = _store.AppendBatch(_id, [
            new("user", "first"), new("assistant", "reply"), new("user", "middle"), new("assistant", "compressed"),
            new("assistant", "", [new("id", "work", "{}")]), new("user", "unanswered")
        ]);
        _store.Compact(_id, rows[3].Sequence, new("user", "summary"), rows[1].Sequence);
        Assert.Throws<InvalidOperationException>(() => Rewind(rows[0].Sequence));
        Assert.Throws<InvalidOperationException>(() => Rewind(rows[2].Sequence));
        Assert.Throws<InvalidOperationException>(() => Rewind(rows[5].Sequence));
        Assert.Null(_store.ApiRewindResult(_id, Workspace, _operation));
        Assert.Equal(rows.Count, _store.Get(_id)!.MessageCount);
    }
}
