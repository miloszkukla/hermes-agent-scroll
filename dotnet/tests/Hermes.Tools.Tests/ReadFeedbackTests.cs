using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class ReadFeedbackTests : ToolFixture
{
    [Fact]
    public async Task DefaultPageShowsTwoThousandLinesAndCanBeContinued()
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var path = Seed("long.md", string.Join('\n', Enumerable.Range(1, 2001)));
        var first = await Run(tools, "read_file", new { path });
        Assert.Equal(2001, first.GetProperty("total_lines").GetInt32());
        Assert.Equal(2001, first.GetProperty("next_offset").GetInt32());
        Assert.EndsWith("2000|2000\n", first.GetProperty("content").GetString());
        var last = await Run(tools, "read_file", new { path, offset = 2001 });
        Assert.Equal("2001|2001\n", last.GetProperty("content").GetString());
        Assert.False(last.GetProperty("truncated").GetBoolean());
        await Run(tools, "write_file", new { path, content = "read both pages" });
    }

    [Fact]
    public async Task APageClippedAtASurrogatePairNeverProducesBrokenUnicode()
    {
        var path = Seed("wide.md", new string('a', 99_983) + "📦" + new string('b', 60) + "\nsecond");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var page = await Run(tools, "read_file", new { path });
        Assert.True(page.GetProperty("truncated_lines").GetBoolean());
        Assert.Equal(2, page.GetProperty("next_offset").GetInt32());
        var display = page.GetProperty("content").GetString()!;
        Assert.DoesNotContain("\uFFFD", display);
        Assert.EndsWith("…\n", display);
    }

    [Fact]
    public async Task EmptyAndPastEndReadsGiveBoundedRecoveryHints()
    {
        await using var tools = new WorkspaceTools(Home, Workspace);
        var path = Seed("empty.md", "");
        var empty = await Run(tools, "read_file", new { path });
        Assert.Contains("empty", empty.GetProperty("hint").GetString());
        File.WriteAllText(path, "one\ntwo\n");
        var past = await Run(tools, "read_file", new { path, offset = int.MaxValue });
        Assert.Equal("", past.GetProperty("content").GetString());
        Assert.Equal(2, past.GetProperty("total_lines").GetInt32());
        Assert.Contains("Retry with offset <= 2", past.GetProperty("hint").GetString());
        Assert.False(past.TryGetProperty("next_offset", out _));
    }

    [Fact]
    public async Task ConflictCountsAreLimitedToBalancedMarkersOnTheReturnedPage()
    {
        const string block = "<<<<<<< HEAD\nours\n=======\ntheirs\n>>>>>>> main\n";
        var path = Seed("source.md", block + block + "<<<<<<< other\n");
        await using var tools = new WorkspaceTools(Home, Workspace);
        var full = await Run(tools, "read_file", new { path });
        Assert.Equal(2, full.GetProperty("conflict_blocks").GetInt32());
        Assert.Contains("merge-conflict", full.GetProperty("_hint").GetString());
        var second = await Run(tools, "read_file", new { path, offset = 6, limit = 5 });
        Assert.Equal(1, second.GetProperty("conflict_blocks").GetInt32());
        var incomplete = await Run(tools, "read_file", new { path, limit = 4 });
        Assert.False(incomplete.TryGetProperty("conflict_blocks", out _));
        Assert.False(incomplete.TryGetProperty("_hint", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStaleTargetWarnsOnBothTheApprovalAndReceiptOnce(bool batch)
    {
        var path = Seed("source.md", "one\ntwo\n");
        var other = Seed("other.md", "unchanged\n");
        var approvals = new List<ApprovalRequest>();
        await using var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            approvals.Add(request);
            return Task.FromResult(true);
        });
        await Run(tools, "read_file", new { path });
        await Run(tools, "read_file", new { path = other });
        File.WriteAllText(path, "one\noutside edit\n");
        JsonElement receipt;
        if (batch)
        {
            const string patch = """
                *** Begin Patch
                *** Update File: source.md
                @@
                -one
                +new
                *** Update File: other.md
                @@
                -unchanged
                +intentional
                *** End Patch
                """;
            receipt = await Run(tools, "patch", new { patch });
        }
        else
            receipt = await Run(tools, "patch", new { path, old_string = "one", new_string = "new" });
        var warning = receipt.GetProperty("_warning").GetString()!;
        Assert.Contains("source.md was modified since last read", warning);
        Assert.DoesNotContain("other.md", warning);
        Assert.DoesNotContain(Workspace, warning);
        Assert.Contains(warning, Assert.Single(approvals).Details);
        Assert.Equal("new\noutside edit\n", File.ReadAllText(path));
        var again = await Run(tools, "patch", new { path, old_string = "new", new_string = "later" });
        Assert.False(again.TryGetProperty("_warning", out _));
        Assert.True((await Call(tools, "write_file", new { path, content = "blind" })).IsError);
    }
}
