using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class ResponseCopyTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesCopy-");
    private readonly SessionStore _store;
    private readonly string _id;
    private string Database => Path.Combine(_root.FullName, "conversations.db");

    public ResponseCopyTests()
    {
        _store = new SessionStore(Database);
        _id = _store.Create("Private").Id;
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }

    private void Execute(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void OrdinalsCountOnlyVisibleAssistantRowsAndSurviveCompaction()
    {
        var rows = _store.AppendBatch(_id, [
            new("system", "private prompt"),
            new("user", "question"),
            new("assistant", "", [new("id", "inspect", "private args")], Reasoning: "hidden thoughts"),
            new("tool", "private output", ToolCallId: "id"),
            new("assistant", "  answer\r\n    line 2\n", Reasoning: "private reasoning"),
            new("user", "follow-up"),
            new("assistant", "a visible step", [new("later", "run", "secret")]),
            new("tool", "result", ToolCallId: "later"),
            new("assistant", "last answer"),
            new("assistant", "  \t\n"),
            new("assistant", "<think>only reasoning</think>"),
            new("assistant", "partial failure", IsError: true),
            new("assistant", "*[interrupted]*")
        ]);
        _store.Compact(_id, rows[4].Sequence, new("assistant", "private handoff"));
        _store.SaveDraft(_id, "held draft");
        var marker = _store.ChangeMarker();
        Assert.Equal(new CopyResponse(4, "last answer"), _store.ResponseForCopy(_id));
        Assert.Equal("  answer\r\n    line 2\n", _store.ResponseForCopy(_id, 2).Text);
        Assert.Equal("a visible step", _store.ResponseForCopy(_id, 3).Text);
        Assert.Equal("partial failure", _store.ResponseForCopy(_id, 7).Text);
        Assert.Equal("*[interrupted]*", _store.ResponseForCopy(_id, 8).Text);
        foreach (int number in new[] { 1, 5, 6 })
            Assert.Throws<InvalidOperationException>(() => _store.ResponseForCopy(_id, number));
        foreach (int number in new[] { int.MinValue, 0, 9, int.MaxValue })
            Assert.Throws<ArgumentOutOfRangeException>(() => _store.ResponseForCopy(_id, number));
        Assert.Equal(marker, _store.ChangeMarker());
        Assert.Equal("held draft", _store.Get(_id)!.Draft);
        Assert.DoesNotContain("last answer", _store.ResponseForCopy(_id).ToString());
    }

    [Fact]
    public void AssistantPartsNeverPromoteToolArgumentsReasoningOrMediaToVisibleText()
    {
        var session = _store.ImportJson("""
            {"messages":[
                {"role":"user","content":[{"type":"legacy","content":"user text"}]},
                {"role":"assistant","content":[
                    {"type":"input_text","text":"first"},{"type":"output_text","text":"second"},
                    {"type":"text","text":"third"},{"content":"legacy"},{"text":"untyped"},"last",
                    {"type":"reasoning","text":"private chain"},{"type":"tool_use","content":"private arguments"},
                    {"type":"metadata","text":"private token"},{"tool_call_id":"key","content":"private value"},
                    {"type":"image_url","text":"private label","image_url":"data:image/png;base64,Ynll"}
                ]},
                {"role":"tool","content":{"type":"legacy","text":"tool text"}},
                {"role":"assistant","content":[
                    {"type":"thinking","content":"private thought"},{"type":"tool_result","text":"private output"},
                    {"type":"image_url","image_url":"https://example.invalid/private"},
                    {"type":true,"text":"private metadata"},false,123
                ]}
            ]}
            """);
        var items = _store.Messages(session.Id);
        Assert.Equal("user text", items[0].Content);
        Assert.Equal("tool text", items[2].Content);
        Assert.Equal("Ynll", Assert.Single(items[1].Attachments!).DataBase64);
        Assert.Empty(items[3].Content);
        var expected = new CopyResponse(1, "first\nsecond\nthird\nlegacy\nuntyped\nlast");
        Assert.Equal(expected, _store.ResponseForCopy(session.Id));
        Assert.Throws<InvalidOperationException>(() => _store.ResponseForCopy(session.Id, 2));
        Assert.DoesNotContain("private", _store.ExportJson(session.Id), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AConversationOfOnlyHiddenAssistantPartsHasNoCopyableAnswer()
    {
        var session = _store.ImportJson("""
            {"messages":[{"role":"assistant","content":[{"type":"thinking","text":"private"}]}]}
            """);
        Assert.Empty(Assert.Single(_store.Messages(session.Id)).Content);
        Assert.Throws<InvalidOperationException>(() => _store.ResponseForCopy(session.Id));
        Assert.Throws<InvalidOperationException>(() => _store.ResponseForCopy(session.Id, 1));
    }

    [Fact]
    public void OnlyTheSelectedActivePrivateChatCanBeRead()
    {
        Assert.Throws<InvalidOperationException>(() => _store.ResponseForCopy(_id));
        var api = _store.Create(apiManaged: true);
        _store.Append(api.Id, new("assistant", "API response"));
        _store.Append(_id, new("assistant", "private answer"));
        using var other = new SessionStore(Database, "other");
        Assert.Throws<KeyNotFoundException>(() => other.ResponseForCopy(_id));
        Assert.Throws<KeyNotFoundException>(() => _store.ResponseForCopy(api.Id, 1));
        string sibling = _store.Create().Id;
        _store.Append(sibling, new("assistant", "different answer"));
        Assert.Equal(new CopyResponse(1, "private answer"), _store.ResponseForCopy(_id));
        _store.Archive(_id, true);
        Assert.Throws<KeyNotFoundException>(() => _store.ResponseForCopy(_id));
        _store.Archive(_id, false);
        _store.Delete(_id);
        Assert.Throws<KeyNotFoundException>(() => _store.ResponseForCopy(_id));
    }

    [Theory]
    [InlineData("[response interrupted]")]
    [InlineData("[interrupt: no assistant output for this turn]")]
    [InlineData("Your request was not processed. Send it again if you still want me to carry it out.")]
    [InlineData("This turn did not complete. Some actions may already have run; verify their effects before resending.")]
    [InlineData("An automated delivery was interrupted and was not run again. Some actions may already have run; verify their effects.")]
    [InlineData("An earlier request in this chat was interrupted before Hermes finished it. It will not be run again. It may have partly run: check what it did before you send it again. The conversation is not paused, so your next message runs normally.")]
    [InlineData("Hermes restarted before it finished your last message, so that request was stopped and will not be run again. It may have partly run: check what it did before you send it again. The conversation is not paused, so your next message runs normally.")]
    public void OnlyAnExactFailureNoticeIsSkippedByDefault(string notice)
    {
        _store.Append(_id, new("assistant", "  " + notice + "\n"));
        Assert.Throws<InvalidOperationException>(() => _store.ResponseForCopy(_id));
        Assert.Equal("  " + notice + "\n", _store.ResponseForCopy(_id, 1).Text);
        string reply = "The notice says " + notice;
        _store.Append(_id, new("assistant", reply));
        _store.Append(_id, new("assistant", notice));
        Assert.Equal(new CopyResponse(2, reply), _store.ResponseForCopy(_id));
    }

    [Fact]
    public void ANewerOversizedResponseNeverFallsBackToAnEarlierAnswer()
    {
        string exact = new('é', CopyResponse.MaxTextBytes / 2);
        _store.Append(_id, new("assistant", exact));
        Assert.Equal(exact, _store.ResponseForCopy(_id).Text);
        _store.Append(_id, new("assistant", exact + "!"));
        foreach (int? selection in new int?[] { null, 2 })
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var error = Assert.Throws<InvalidOperationException>(() => _store.ResponseForCopy(_id, selection));
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Contains("1 MiB", error.Message);
            Assert.True(allocated < 256 * 1024);
        }
        Assert.Equal(exact, _store.ResponseForCopy(_id, 1).Text);
    }

    [Fact]
    public void ALongTranscriptNeverDeserializesMetadataAttachmentsOrUnrelatedContent()
    {
        var first = _store.Append(_id, new("assistant", "first"));
        Execute($"""
            UPDATE messages SET attachments='invalid'||hex(zeroblob(1048576)),tool_calls='invalid',
                reasoning=hex(zeroblob(1048576)) WHERE id={first.Sequence};
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<12000)
            INSERT INTO messages(session_id,role,content,timestamp,is_error,active,visible)
            SELECT '{_id}','assistant','',0,0,1,1 FROM n;
            UPDATE sessions SET draft=hex(zeroblob(1048576)) WHERE id='{_id}';
            """);
        Assert.Equal("first", _store.ResponseForCopy(_id).Text);
        _store.Append(_id, new("assistant", "last"));
        long before = GC.GetAllocatedBytesForCurrentThread();
        var last = _store.ResponseForCopy(_id);
        var original = _store.ResponseForCopy(_id, 1);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(new CopyResponse(12002, "last"), last);
        Assert.Equal(new CopyResponse(1, "first"), original);
        Assert.True(allocated < 256 * 1024);
    }

    [Fact]
    public void ALongRunOfWhitespaceIsBoundedByCumulativeTextBytes()
    {
        _store.Append(_id, new("assistant", "first"));
        Execute($"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<9)
            INSERT INTO messages(session_id,role,content,timestamp,is_error,active,visible)
            SELECT '{_id}','assistant',printf('%1048576s',''),0,0,1,1 FROM n
            """);
        Assert.Contains("/copy NUMBER", Assert.Throws<InvalidOperationException>(() => _store.ResponseForCopy(_id)).Message);
        Assert.Equal("first", _store.ResponseForCopy(_id, 1).Text);
    }

    [Fact]
    public void BareLookupStopsAtItsScanLimitAndAnExplicitSelectionStillWorks()
    {
        _store.Append(_id, new("assistant", "first"));
        Execute($"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<1025)
            INSERT INTO messages(session_id,role,content,timestamp,is_error,active,visible)
            SELECT '{_id}','assistant','<think>private</think>',0,0,1,1 FROM n
            """);
        var error = Assert.Throws<InvalidOperationException>(() => _store.ResponseForCopy(_id));
        Assert.Contains("/copy NUMBER", error.Message);
        Assert.Equal("first", _store.ResponseForCopy(_id, 1).Text);
    }

    [Theory]
    [InlineData("4142004344")]
    [InlineData("FFAF")]
    public void ACorruptOrNullTerminatedReplyCannotBeSilentlyTruncated(string hex)
    {
        long sequence = _store.Append(_id, new("assistant", "old")).Sequence;
        Execute($"UPDATE messages SET content=CAST(X'{hex}' AS TEXT) WHERE id={sequence}");
        Assert.Throws<InvalidOperationException>(() => _store.ResponseForCopy(_id));
    }
}
