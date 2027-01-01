using Hermes.Core;

namespace Hermes.Storage.Tests;

public sealed partial class TranscriptPageTests
{
    [Fact]
    public void LiteralUnicodeSearchReturnsNewestVisibleConversationRowsAndExcludesPrivateFields()
    {
        const string literal = """ŻÓŁĆ_100% "A" * OR []""";
        var rows = _writer.AppendBatch(_id, [
            new("system", literal), new("developer", literal), new("unknown", literal),
            new("user", $"First {literal} {literal}"), new("assistant", "none", Reasoning: literal),
            new("assistant", "", [new("call", "function", literal)]),
            new("tool", $"Result {literal}", ToolCallId: "call", ToolName: "function"),
            new("user", "none", Attachments: [new(literal, "text/plain", "AAAA")]),
            new("assistant", literal.ToLowerInvariant())
        ]);
        _writer.Compact(_id, rows[4].Sequence, new("user", literal));
        _writer.Append(_writer.Create("sibling").Id, new("user", literal));
        _writer.SaveDraft(_id, literal);
        _writer.EnqueueInput(_id, literal, []);
        var results = _store.FindMessages(_id, literal, token: Token);
        Assert.Equal([rows[8].Sequence, rows[6].Sequence, rows[3].Sequence], results.Select(m => m.Sequence));
        Assert.Equal(["assistant", "tool", "user"], results.Select(m => m.Role));
        Assert.All(results, hit => Assert.Contains(literal, hit.Snippet, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(results.Take(2), _store.FindMessages(_id, literal, 2, Token));
        var exact = _store.HistoryAround(_id, results[2].Sequence, token: Token)!;
        Assert.Equal(rows[3], exact.Messages[0]);
        Assert.Empty(_store.FindMessages(_id, "not there", token: Token));
        Assert.Empty(_store.FindMessages(_id, "  ", token: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.FindMessages(_id, new string('x', 257), token: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.FindMessages(_id, "a", 0, Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.FindMessages(_id, "a", 501, Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4000)]
    [InlineData(8111)]
    [InlineData(8176)]
    [InlineData(8189)]
    [InlineData(8191)]
    [InlineData(8192)]
    [InlineData(16381)]
    [InlineData(32764)]
    public void StreamingFindHandlesACharacterOrLiteralSplitBetweenChunksWithoutBreakingSurrogates(int prefix)
    {
        const string term = "🔎 ÖSTERREICH \U00010400";
        string text = new string('x', prefix) + term + string.Concat(Enumerable.Repeat("💡", 12000));
        var row = _writer.Append(_id, new("tool", text));
        var match = Assert.Single(_store.FindMessages(_id, "🔎 österreich \U00010428", token: Token));
        Assert.Equal(row.Sequence, match.Sequence);
        Assert.Equal("tool", match.Role);
        Assert.Contains(term, match.Snippet);
        Assert.DoesNotContain('\ufffd', match.Snippet);
        Assert.True(new System.Text.UTF8Encoding(false, true).GetByteCount(match.Snippet) > 0);
        Assert.InRange(match.Snippet.Length, term.Length, term.Length + 132);
        Assert.EndsWith("…", match.Snippet);
    }

    [Fact]
    public void LargeMessageSearchStreamsTheWholeFieldButReturnsOnlyBoundedExcerpts()
    {
        string query = new string('z', 256);
        string body = string.Concat(Enumerable.Repeat("💡", 16000)) + query + " end";
        var first = _writer.Append(_id, new("assistant", body));
        var last = _writer.Append(_id, new("user", "text"));
        Execute("""
            UPDATE messages SET content=printf('%.*c',2097152,'x')||printf('%.*c',256,'z')||' end',
                attachments='invalid', tool_calls='malformed', reasoning='private'
            WHERE id=$sequence
            """, last.Sequence);
        Assert.Empty(_store.FindMessages(_id, "warm up", token: Token));
        long before = GC.GetAllocatedBytesForCurrentThread();
        var result = _store.FindMessages(_id, query, token: Token);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 1024 * 1024, $"Streaming a 2 MiB field allocated {allocated:N0} bytes.");
        Assert.Equal([last.Sequence, first.Sequence], result.Select(item => item.Sequence));
        Assert.All(result, item =>
        {
            Assert.EndsWith(query + " end", item.Snippet);
            Assert.StartsWith("…", item.Snippet);
            Assert.InRange(item.Snippet.Length, query.Length, 388);
        });
    }

    [Fact]
    public async Task PageBoundsAndSessionCountsAreCapturedWithTheRowsEvenDuringConcurrentCommits()
    {
        var writing = Task.Run(() =>
        {
            for (int i = 0; i < 50; i++)
                _writer.AppendBatch(_id, [new("user", $"q{i}"), new("assistant", $"a{i}")]);
        }, Token);

        void Check()
        {
            var page = _store.HistoryPage(_id, limit: 6, token: Token)!;
            int count = page.Session.MessageCount;
            Assert.Equal(0, count % 2);
            Assert.Equal(Math.Min(count, 6), page.Messages.Count);
            Assert.Equal(count > 6, page.HasOlder);
            Assert.False(page.HasNewer || page.Reset);
            if (count > 0)
            {
                Assert.Equal($"a{count / 2 - 1}", page.Messages[^1].Content);
                Assert.Equal(page.Messages[^1].Sequence, page.LastSequence);
            }
        }

        for (int i = 0; i < 50 && !writing.IsCompleted; i++)
        {
            Check();
            await Task.Yield();
        }
        await writing;
        Check();
    }
}
