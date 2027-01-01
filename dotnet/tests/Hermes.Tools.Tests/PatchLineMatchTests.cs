using System.Text;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class PatchLineMatchTests : ToolFixture
{
    [Theory]
    [InlineData("  one\n   two\n", "one\n two", "one\n updated", "  one\n   updated\n")]
    [InlineData("\tone  \r\n\t\ttwo\r\n", "one\n\ttwo", "one\n\tupdated", "\tone  \r\n\t\tupdated\r\n")]
    [InlineData("head\none\r\ntwo\nthree\r\ntail", "one\ntwo\nthree", "1\n2\n3", "head\n1\r\n2\n3\r\ntail")]
    [InlineData("before\r\ntext  \r\nafter", "text\n", "edited\n", "before\r\nedited\r\nafter")]
    [InlineData("one\ntwo\n", "2|two", "2|updated", "one\nupdated\n")]
    [InlineData("one\ntwo\n", "1|one\n2|two", "2|updated", "updated\n")]
    [InlineData("one\ntwo", "1|one\n2|two\n", "1|one\n2|updated\n", "one\nupdated")]
    [InlineData("one\n\ntwo\n", "1|one\n\n3|two", "1|first\n\n3|second", "first\n\nsecond\n")]
    [InlineData("one\nsecond\r\nlast", "2|second\n", "new", "one\nnew\r\nlast")]
    [InlineData("one\nsecond\r\nlast", "2|second", "new\n", "one\nnew\r\nlast")]
    [InlineData("one\nsecond\r\nlast", "2|second", "", "one\nlast")]
    public async Task FallbackMatchesOnlyWholeLinesAndKeepsTheActualDiffAndEncoding(
        string source, string oldText, string newText, string expected)
    {
        var path = Seed("source.md", "");
        var encoding = new UTF8Encoding(true, true);
        File.WriteAllText(path, source, encoding);
        ApprovalRequest? seen = null;
        await using var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            seen = request;
            return Task.FromResult(true);
        });
        var result = await Run(tools, "patch", new { path, old_string = oldText, new_string = newText });
        Assert.Equal(encoding.GetBytes("\uFEFF" + expected), File.ReadAllBytes(path));
        Assert.NotNull(seen);
        Assert.Contains(result.GetProperty("note").GetString()!, seen.Details);
        Assert.Contains(result.GetProperty("diff").GetString()!, seen.Details);
        Assert.True(result.GetProperty("verified").GetBoolean());
        Assert.False((await tools.UndoAsync(Allow, Token)).IsError);
        Assert.Equal(encoding.GetBytes("\uFEFF" + source), File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("two\none\n", "1|one", "2|updated")]
    [InlineData("one\none\n", "1|one", "1|updated")]
    [InlineData("  one\n  two\n  one\n  two\n", "one\ntwo", "updated")]
    [InlineData("one\ntwo\n", "1|one\n3|two", "new")]
    [InlineData("one\ntwo\n", "1|one\n2|two", "1|new\nthird")]
    [InlineData("one\ntwo\n", "1|one\n2|two", "1|one\n3|three")]
    [InlineData("a = 4\n", "1|4", "1|5")]
    [InlineData("real\n2|fake\n", "1|real", "1|updated")]
    [InlineData("one\n    two", "one\ntwo", "one\nupdated")]
    [InlineData("some   literal\n", "some literal", "changed")]
    [InlineData("Final line", "Final line\n", "update\n")]
    [InlineData("password=fixture-secret\n", "1|password=***", "2|new")]
    public async Task AmbiguousPartialOrStaleContextNeverReachesApproval(string source, string oldText, string newText)
    {
        var path = Seed("source.md", source);
        await using var tools = new WorkspaceTools(Home, Workspace, (_, _) =>
            throw new Xunit.Sdk.XunitException("An ambiguous edit reached approval."));
        var result = await Call(tools, "patch", new { path, old_string = oldText, new_string = newText, replace_all = true });
        Assert.True(result.IsError);
        Assert.DoesNotContain("fixture-secret", result.Content);
        Assert.Equal(source, File.ReadAllText(path));
        Assert.Empty(tools.Checkpoints);
    }

    [Fact]
    public async Task ExactNumberedDataHasPriorityOverDisplayRecovery()
    {
        var path = Seed("real.md", "1|one\n2|two\n");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var result = await Run(tools, "patch", new { path, old_string = "1|one\n2|two", new_string = "1|one\n2|updated" });
        Assert.False(result.TryGetProperty("note", out _));
        Assert.Equal("1|one\n2|updated\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task ARecoveredPatchStillRequiresApprovalAndRechecksTheBytes()
    {
        var path = Seed("source.md", "first\nsecond\n");
        var edit = new { path, old_string = "1|first", new_string = "1|updated" };
        await using var denied = new WorkspaceTools(Home, Workspace, Deny);
        Assert.True((await Call(denied, "patch", edit)).IsError);
        Assert.Equal("first\nsecond\n", File.ReadAllText(path));
        await using var stale = new WorkspaceTools(Home, Workspace, (_, _) =>
        {
            File.WriteAllText(path, "outside edit\n");
            return Task.FromResult(true);
        });
        Assert.True((await Call(stale, "patch", edit)).IsError);
        Assert.Equal("outside edit\n", File.ReadAllText(path));
    }
}
