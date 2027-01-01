using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Storage.Tests;

public sealed partial class TranscriptPageTests
{
    [Fact]
    public void TheByteBudgetCountsUtf8AndAllStoredPayloadFieldsBeforeMaterialization()
    {
        var older = _writer.Append(_id, new("user", new string('a', 100)));
        var exact = _writer.Append(_id, new("assistant", new string('界', 45), [new("id", "example", "{\"x\":1}")],
            ToolCallId: "tool-id", ToolName: "tool-name", IsError: true, Attachments: [new("note", "text/plain", "YWJj")],
            Reasoning: "note 📝"));
        int required = Encoding.UTF8.GetByteCount(exact.Role + exact.Content + exact.ToolCallId + exact.ToolName + exact.Reasoning)
            + JsonSerializer.SerializeToUtf8Bytes(exact.ToolCalls).Length + JsonSerializer.SerializeToUtf8Bytes(exact.Attachments).Length;
        var page = _store.HistoryPage(_id, maxBytes: required, token: Token)!;
        Assert.Equal(required, page.PayloadBytes);
        Assert.Empty(page.PreviewSequences);
        EqualMessages([exact], page.Messages);
        Assert.True(page.HasOlder);
        Assert.False(page.HasNewer);
        var preview = _store.HistoryPage(_id, maxBytes: required - 1, token: Token)!;
        Assert.InRange(preview.PayloadBytes, 1, required - 1);
        Assert.Equal(exact.Sequence, Assert.Single(preview.PreviewSequences));
        var shown = Assert.Single(preview.Messages);
        Assert.Equal(exact.Sequence, shown.Sequence);
        Assert.Equal(exact.Role, shown.Role);
        Assert.Equal(exact.Content, shown.Content);
        Assert.Equal(exact.Timestamp, shown.Timestamp);
        Assert.True(shown.IsError);
        Assert.Null(shown.Attachments);
        Assert.Null(shown.ToolCalls);
        Assert.Null(shown.Reasoning);
        Assert.Null(shown.ToolCallId);
        Assert.Null(shown.ToolName);
        EqualMessages([exact], [_store.Message(_id, shown.Sequence)!]);
        Assert.Equal(older, Assert.Single(_store.HistoryPage(_id, shown.Sequence, token: Token)!.Messages));
    }

    [Fact]
    public void OversizedRowsYieldOneNavigablePreviewWithoutSplittingAUnicodeCharacter()
    {
        var previous = _writer.Append(_id, new("user", "before"));
        var large = _writer.Append(_id, new("assistant", new string('x', 118) + "📎" + new string('a', 6000)));
        var later = _writer.Append(_id, new("user", "after"));
        var latest = _store.HistoryPage(_id, maxBytes: 128, token: Token)!;
        Assert.Equal(later, Assert.Single(latest.Messages));
        var older = _store.HistoryPage(_id, beforeSequence: later.Sequence, maxBytes: 128, token: Token)!;
        Assert.Equal(large.Sequence, Assert.Single(older.PreviewSequences));
        Assert.True(older.HasOlder && older.HasNewer);
        Assert.Equal(new string('x', 118), Assert.Single(older.Messages).Content);
        Assert.Equal(127, older.PayloadBytes);
        var newer = _store.HistoryPage(_id, afterSequence: previous.Sequence, maxBytes: 128, token: Token)!;
        Assert.Equal(older.Messages, newer.Messages);
        var exact = _store.HistoryAround(_id, large.Sequence, maxBytes: 128, token: Token)!;
        Assert.Equal(older.Messages, exact.Messages);
        Assert.Equal(previous, Assert.Single(_store.HistoryPage(_id, beforeSequence: older.FirstSequence, token: Token)!.Messages));
        Assert.Equal(later, Assert.Single(_store.HistoryPage(_id, afterSequence: older.LastSequence, token: Token)!.Messages));
        Assert.Equal(large, _store.Message(_id, large.Sequence));
    }

    [Fact]
    public void InvalidJsonOutsideTheSelectedRangeAndInsideAnOversizedRowIsNeverDecoded()
    {
        var old = _writer.Append(_id, new("user", "old"));
        var latest = _writer.Append(_id, new("user", "new", Attachments: [new("name.md", "text/plain", "ZmlsZQ==")]));
        var after = _writer.Append(_id, new("assistant", ""));
        Execute("UPDATE messages SET attachments='not json' WHERE id=$sequence", old.Sequence);
        Execute("UPDATE messages SET tool_calls=printf('%.*c',65536,'x') WHERE id=$sequence", after.Sequence);
        Assert.Throws<JsonException>(() => _store.Messages(_id));
        Assert.Throws<JsonException>(() => _store.Message(_id, old.Sequence));
        Assert.Throws<JsonException>(() => _store.Message(_id, after.Sequence));
        EqualMessages([latest], [_store.LatestUserMessage(_id)!]);
        EqualMessages([latest], [_store.Message(_id, latest.Sequence)!]);
        EqualMessages([latest], _store.HistoryPage(_id, beforeSequence: after.Sequence, limit: 1, token: Token)!.Messages);
        EqualMessages([latest], _store.HistoryPage(_id, afterSequence: old.Sequence, limit: 1, token: Token)!.Messages);
        var preview = _store.HistoryPage(_id, maxBytes: 128, token: Token)!;
        Assert.Equal(after.Sequence, Assert.Single(preview.PreviewSequences));
        Assert.NotEmpty(Assert.Single(preview.Messages).Content);
        Assert.InRange(preview.PayloadBytes, 1, 128);
        Assert.Equal(old.Sequence, Assert.Single(_store.FindMessages(_id, "old", token: Token)).Sequence);
    }

    [Fact]
    public void LeadingToolArgumentsHaveTheirOwnLookbackAndShareThePayloadLimit()
    {
        var use = _writer.Append(_id, new("assistant", "", [
            new("one", "inspect", "{}"), new("two", "inspect", "requested"), new("other", "private", new string('s', 200))
        ]));
        _writer.Append(_id, new("tool", "first", ToolCallId: "one"));
        var result = _writer.Append(_id, new("tool", "second", ToolCallId: "two"));
        Execute("UPDATE messages SET attachments='not json' WHERE id=$sequence", use.Sequence);
        var page = _store.HistoryPage(_id, limit: 1, token: Token)!;
        Assert.Equal(result, Assert.Single(page.Messages));
        var argument = Assert.Single(page.LeadingToolArguments);
        Assert.Equal("two", argument.Key);
        Assert.Equal("requested", argument.Value);
        Assert.Equal(Encoding.UTF8.GetByteCount("toolsecondtwo") + JsonSerializer.SerializeToUtf8Bytes(use.ToolCalls).Length,
            page.PayloadBytes);
        Assert.Empty(_store.HistoryPage(_id, maxBytes: 128, limit: 1, token: Token)!.LeadingToolArguments);
        _writer.Append(_id, new("user", "new turn"));
        _writer.Append(_id, new("tool", "unrelated", ToolCallId: "two"));
        Assert.Empty(_store.HistoryPage(_id, limit: 1, token: Token)!.LeadingToolArguments);
        _writer.Append(_id, new("assistant", "", [new("two", "inspect", new string('x', 65536))]));
        _writer.Append(_id, new("tool", "too large", ToolCallId: "two"));
        Assert.Empty(_store.HistoryPage(_id, limit: 1, token: Token)!.LeadingToolArguments);
        _writer.Append(_id, new("assistant", "", [new("two", "inspect", "earlier")]));
        for (int i = 0; i < 17; i++) _writer.Append(_id, new("tool", "receipt", ToolCallId: "two"));
        Assert.Empty(_store.HistoryPage(_id, limit: 1, token: Token)!.LeadingToolArguments);
    }

    [Fact]
    public void MultiMegabyteAttachmentHistoryDoesNotAllocateInProportionToTheStoredPayload()
    {
        // Populate 24 MiB directly in SQLite so fixture construction cannot affect the managed allocation measurement.
        var rows = _writer.AppendBatch(_id, Enumerable.Range(0, 24).Select(i => new ChatMessage("user", $"row {i}")).ToArray());
        Execute("""
            UPDATE messages SET attachments='[{"Name":"file","MediaType":"text/plain","DataBase64":"'
                ||printf('%.*c',1048576,'Z')||'"}]'
            """);
        var tail = _writer.Append(_id, new("assistant", "newest"));
        TranscriptPage Read() => _store.HistoryPage(_id, beforeSequence: tail.Sequence, maxBytes: 4096, token: Token)!;
        Assert.Equal(rows[^1].Sequence, Assert.Single(Read().PreviewSequences));
        long before = GC.GetAllocatedBytesForCurrentThread();
        var page = Read();
        for (int i = 0; i < 7; i++)
            page = _store.HistoryPage(_id, beforeSequence: page.FirstSequence, maxBytes: 4096, token: Token)!;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 2 * 1024 * 1024, $"Eight bounded reads allocated {allocated:N0} bytes.");
        Assert.Equal(rows[^8].Sequence, Assert.Single(page.PreviewSequences));
        Assert.Null(Assert.Single(page.Messages).Attachments);
        Assert.Equal(tail, Assert.Single(_store.HistoryPage(_id, limit: 1, token: Token)!.Messages));
        Assert.Equal(1048576, Assert.Single(_store.Message(_id, page.FirstSequence)!.Attachments!).DataBase64.Length);
    }
}
