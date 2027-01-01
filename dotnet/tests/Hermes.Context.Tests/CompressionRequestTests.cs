using Hermes.Core;

namespace Hermes.Context.Tests;

public sealed class CompressionRequestTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(null, false, null, null)]
    [InlineData("  \t ", false, null, null)]
    [InlineData(" Keep   the API changes ", false, null, "Keep the API changes")]
    [InlineData("Review --dry-run pending --preview tests", true, null, "Review pending tests")]
    [InlineData("--PREVIEW", true, null, null)]
    [InlineData("here", false, 2, null)]
    [InlineData(" Here  1 ", false, 1, null)]
    [InlineData("up TO here", false, 2, null)]
    [InlineData("--preview up to here 9", true, 9, null)]
    [InlineData("-k\t23 --dryrun", true, 23, null)]
    [InlineData("--keep 100", false, 100, null)]
    [InlineData("--Keep=7", false, 7, null)]
    [InlineData("—keep=3 –preview", true, 3, null)]
    [InlineData("−k 2 --dry-run", true, 2, null)]
    [InlineData("Hereafter changes", false, null, "Hereafter changes")]
    public void ParseAcceptsFocusAndExchangeBoundaries(string? input, bool preview, int? keep, string? focus)
    {
        Assert.Equal(new CompressionRequest(preview, keep, focus), CompressionRequest.Parse(input));
    }

    [Theory]
    [InlineData("--aggressive")]
    [InlineData("--dryrun --Aggressive")]
    [InlineData("my focus —aggressive")]
    [InlineData("my focus --unknown")]
    [InlineData("-h")]
    [InlineData("--preview=x")]
    [InlineData("-k")]
    [InlineData("--keep")]
    [InlineData("--keep=")]
    [InlineData("--keep abc")]
    [InlineData("--keep -1")]
    [InlineData("--keep=0")]
    [InlineData("--keep=101")]
    [InlineData("--keep=999999999999999999999999999")]
    [InlineData("here -1")]
    [InlineData("up to here 0")]
    [InlineData("here 2 --keep=3")]
    [InlineData("here 1 extra")]
    [InlineData("focus --keep 3")]
    public void MalformedOptionsNeverFallThroughAsAFocus(string input) =>
        Assert.Throws<ArgumentException>(() => CompressionRequest.Parse(input));

    [Fact]
    public async Task BoundaryPreservesCompleteParallelToolGroupsAndEveryRecentImage()
    {
        ChatMessage[] messages =
        [
            new("system", "fixed policy", Sequence: 1),
            new("developer", "additional rules", Sequence: 2),
            new("user", "earlier " + new string('a', 8_000), Sequence: 3),
            new("assistant", "", [new("old", "lookup", "{}")], Sequence: 4),
            new("tool", "old tool result", ToolCallId: "old", Sequence: 5),
            new("assistant", "earlier answer", Sequence: 6),
            new("user", "protected first", Sequence: 7),
            new("assistant", "", [new("one", "read", "{}"), new("two", "search", "{}")], Sequence: 8),
            new("tool", "protected result one", ToolCallId: "one", Sequence: 9,
                Attachments: [new("protected-image-one", "image/png", "AQ==")]),
            new("tool", "protected result two", ToolCallId: "two", Sequence: 10,
                Attachments: [new("protected-image-two", "image/png", "Ag==")]),
            new("assistant", "protected answer one", Sequence: 11),
            new("user", "protected last", Sequence: 12, Attachments: [new("private", "image/jpeg", "Aw==")]),
            new("assistant", "protected final", Sequence: 13)
        ];
        string? submitted = null;
        var compressor = new ContextCompressor(64_000, 4_096, summarize: (prompt, _) =>
        {
            submitted = prompt;
            return Task.FromResult("The earlier exchange was summarized.");
        });
        var result = await compressor.CompressAsync(messages, force: true, cancellationToken: Token, keepLast: 2);
        Assert.True(result.Changed);
        Assert.False(result.UsedFallback);
        Assert.Equal(2, result.AfterSequence);
        Assert.Equal(6, result.ThroughSequence);
        Assert.Equal("user", result.Summary?.Role);
        Assert.Equal(messages[..2], result.Messages.Take(2));
        Assert.Equal(messages[6..], result.Messages.Skip(3));
        var normalized = ContextCompressor.Normalize(result.Messages);
        Assert.Equal("user", normalized[2].Role);
        Assert.EndsWith("protected first", normalized[2].Content);
        Assert.Equal(messages[7..], normalized.Skip(3));
        Assert.Equal(ContextCompressor.EstimateTokens(result.Messages), result.TokensAfter);
        Assert.Contains("old tool result", submitted);
        Assert.DoesNotContain("protected", submitted);
        Assert.DoesNotContain("fixed policy", submitted);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(2, 100)]
    public async Task InsufficientExchangesNeverFallBackToABroaderCut(int exchanges, int keep)
    {
        var calls = 0;
        var compressor = new ContextCompressor(4_096, 1_024, summarize: (_, _) =>
        {
            calls++;
            return Task.FromResult("unexpected");
        });
        var rows = new List<ChatMessage> { new("system", "policy") };
        for (var index = 0; index < exchanges; index++)
        {
            rows.Add(new("user", new string('a', 10_000)));
            rows.Add(new("assistant", new string('b', 10_000)));
        }
        var result = await compressor.CompressAsync(rows, cancellationToken: Token, keepLast: keep);
        Assert.False(result.Changed);
        Assert.Null(result.Summary);
        Assert.Equal(0, calls);
        Assert.Same(rows, result.Messages);
    }

    [Fact]
    public async Task OversizedProtectedTailNeverRelaxesTheRequestedBoundary()
    {
        var calls = 0;
        var compressor = new ContextCompressor(4_096, 1_024, summarize: (_, _) =>
        {
            calls++;
            return Task.FromResult("unexpected");
        });
        ChatMessage[] rows =
        [
            new("user", "old task"), new("assistant", new string('a', 20_000)),
            new("user", "latest task"), new("assistant", new string('b', 20_000))
        ];
        var result = await compressor.CompressAsync(rows, cancellationToken: Token, keepLast: 1);
        Assert.False(result.Fits);
        Assert.False(result.Changed);
        Assert.Equal(0, calls);
        Assert.Same(rows, result.Messages);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public async Task DirectCallRejectsInvalidCountsBeforeDoingWork(int keep)
    {
        var compressor = new ContextCompressor();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            compressor.CompressAsync([], cancellationToken: Token, keepLast: keep));
    }
}
