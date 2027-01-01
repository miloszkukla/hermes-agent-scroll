using System.Text;
using Hermes.Core;

namespace Hermes.Code.Tests;

public sealed class OutputCaptureTests
{
    private static CodeRpc Empty(params string[] secrets) => new([], 0, (_, _) =>
        Task.FromResult(new ToolResult("{}")), secrets);

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(49_999, 13)]
    [InlineData(50_000, 8192)]
    [InlineData(50_001, 50_001)]
    [InlineData(66_384, 1327)]
    [InlineData(66_385, 4096)]
    [InlineData(140_000, 140_000)]
    [InlineData(140_000, 391)]
    public void HeadAndTailFollowTheRawByteBudgetAcrossChunkBoundaries(int length, int chunkSize)
    {
        var input = string.Concat(Enumerable.Range(0, length).Select(i => (char)('a' + i % 21)));
        var capture = new OutputCapture(50_000);
        foreach (var bytes in Encoding.UTF8.GetBytes(input).Chunk(chunkSize)) capture.Append(bytes);
        var expected = length <= 50_000 ? input : input[..20_000] + "\n[... output truncated ...]\n" + input[^30_000..];
        Assert.Equal(expected, capture.Text(Empty()));
        Assert.Equal(length > 50_000, capture.Truncated);
        Assert.Equal(Math.Min(length, 50_000), capture.Captured);
        Assert.Equal(length, capture.Total);
    }

    [Fact]
    public void TruncationDoesNotSplitMultibyteScalarsOrExposeSecretFragments()
    {
        const string privateText = "synthetic-private-output-value";
        var capture = new OutputCapture(50_000);
        var message = new string('a', 19_990) + privateText + new string('b', 60_000) + privateText + new string('c', 29_990);
        capture.Append(Encoding.UTF8.GetBytes(message));
        var text = capture.Text(Empty(privateText));
        Assert.DoesNotContain("synthetic", text);
        Assert.DoesNotContain("output-value", text);
        Assert.Contains("***", text);
        var unicode = new OutputCapture(50_000);
        unicode.Append(Encoding.UTF8.GetBytes("a" + string.Concat(Enumerable.Repeat("🐎", 20_000)) + "z"));
        var result = unicode.Text(Empty());
        Assert.StartsWith("a🐎", result);
        Assert.EndsWith("🐎z", result);
        Assert.DoesNotContain('�', result);
    }
}
