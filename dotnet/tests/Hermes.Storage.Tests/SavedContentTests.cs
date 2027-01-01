using Hermes.Core;

namespace Hermes.Storage.Tests;

public sealed partial class TranscriptPageTests
{
    [Fact]
    public void SavedContentFindsOnlyOriginalCodeAndWebReceiptsInThisProfile()
    {
        const string example = "~~~sh\ntrue\n~~~";
        var rows = _writer.AppendBatch(_id, [
            new("user", example), new("system", example), new("developer", example),
            new("assistant", example, Attachments: [new("file", "text/plain", "cHJpdmF0ZQ==")], Reasoning: "private"),
            new("tool", "original", ToolName: "web_search"), new("tool", "old snapshot", ToolName: "browser_snapshot"),
            new("tool", "failed", ToolName: "web_extract", IsError: true),
            new("tool", "body", ToolName: "read_file"), new("assistant", "question", Reasoning: example)
        ]);
        _writer.Compact(_id, rows[7].Sequence, new("user", example));
        _writer.Append(_writer.Create("sibling").Id, new("assistant", example));
        using var other = new SessionStore(Database, "other");
        Assert.Empty(other.ReadSavedContent(_id, SavedContent.Code, token: Token).Messages);
        var code = Assert.Single(_store.ReadSavedContent(_id, SavedContent.Code, token: Token).Messages);
        Assert.Equal(rows[3].Sequence, code.Sequence);
        Assert.Equal(example, code.Content);
        Assert.Null(code.Reasoning);
        Assert.Null(code.Attachments);
        Assert.Equal(["old snapshot", "original"],
            _store.ReadSavedContent(_id, SavedContent.Web, token: Token).Messages.Select(row => row.Content));
    }

    [Fact]
    public void SavedContentPagesMovePastOversizedRowsWithoutReturningPartialCode()
    {
        var original = _writer.Append(_id, new("assistant", "```cs\nint first;\n```"));
        var large = _writer.Append(_id, new("assistant", "~~~cs\n" + new string('A', 3 * 1024 * 1024)));
        _writer.AppendBatch(_id, Enumerable.Range(0, 64).Select(i => new ChatMessage("assistant", $"~~~cs\n{i}\n~~~")).ToArray());
        var first = _store.ReadSavedContent(_id, SavedContent.Code, token: Token);
        Assert.Equal(64, first.Messages.Count);
        Assert.Equal(first.Messages[^1].Sequence, first.Before);
        var older = _store.ReadSavedContent(_id, SavedContent.Code, first.Before, Token);
        Assert.Equal(original.Content, Assert.Single(older.Messages).Content);
        Assert.Equal(large.Sequence, Assert.Single(older.Oversized));
        Assert.Null(older.Before);
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.ReadSavedContent(_id, SavedContent.Code, 0, Token));
        Assert.Throws<OperationCanceledException>(() =>
            _store.ReadSavedContent(_id, SavedContent.Code, token: new CancellationToken(true)));
    }
}
