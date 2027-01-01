using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class ReadCoverageTests : ToolFixture
{
    [Fact]
    public void ReadLimitAppliesToBytesAndIncludesTheExactBoundary()
    {
        var path = Seed("unicode.md", "éé");
        var scope = new FileAccessPolicy(Workspace);
        Assert.Equal("éé"u8.ToArray(), scope.ReadBytes(path, 4));
        Assert.Throws<IOException>(() => scope.ReadBytes(path, 3));
        Assert.Empty(scope.ReadBytes(Seed("empty.md", ""), 0));
    }

    private static Task<ToolResult> Replace(WorkspaceTools tools, string path) =>
        Call(tools, "write_file", new { path, content = "replacement" });

    private static async Task Blocked(WorkspaceTools tools, string path)
    {
        var before = File.ReadAllBytes(path);
        var result = await Replace(tools, path);
        Assert.True(result.IsError);
        Assert.True(JsonElement.Parse(result.Content).GetProperty("stale_write_blocked").GetBoolean());
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(4, 3, 1, 2)]
    [InlineData(3, 1, 4, 2)]
    [InlineData(1, 3, 2, 4)]
    [InlineData(2, 3, 4, 1)]
    public async Task OutOfOrderPagesMergeOnlyAfterTheLastGapCloses(int a, int b, int c, int d)
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var path = Seed("source.md", "one\ntwo\nthree\nfour");
        foreach (var offset in new[] { a, b, c, b })
            await Run(tools, "read_file", new { path, offset, limit = 1 });
        await Blocked(tools, path);
        await Run(tools, "read_file", new { path, offset = d, limit = 1 });
        Assert.False((await Replace(tools, path)).IsError);
        Assert.Equal("replacement", File.ReadAllText(path));
    }

    [Fact]
    public async Task OverlappingAndTailReadsCompleteTheCurrentVersionOnly()
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var path = Seed("source.md", "one\ntwo\nthree\nfour\nfive\n");
        await Run(tools, "read_file", new { path, offset = -3 });
        File.WriteAllText(path, "one\ntwo\nthree\nfour\nedited\n");
        await Run(tools, "read_file", new { path, offset = 1, limit = 3 });
        await Run(tools, "read_file", new { path, offset = int.MaxValue });
        await Blocked(tools, path);
        await Run(tools, "read_file", new { path, offset = -2 });
        Assert.False((await Replace(tools, path)).IsError);
    }

    [Fact]
    public async Task EmptyFilesNeedAnActualFirstPage()
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var path = Seed("empty.md", "");
        await Run(tools, "read_file", new { path, offset = 2 });
        await Blocked(tools, path);
        await Run(tools, "read_file", new { path });
        Assert.False((await Replace(tools, path)).IsError);
    }

    [Fact]
    public async Task ClippedLinesNeverBridgeAPagingGap()
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var path = Seed("long.md", "one\n" + new string('a', 100_001) + "\nthree\n");
        await Run(tools, "read_file", new { path, offset = 3 });
        var middle = await Run(tools, "read_file", new { path, offset = 2 });
        Assert.True(middle.GetProperty("truncated_lines").GetBoolean());
        await Run(tools, "read_file", new { path, limit = 1 });
        await Blocked(tools, path);
    }

    [Fact]
    public async Task CompleteAndBlindFilesStaySeparateInAMultiFilePatch()
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var read = Seed("read.md", "one\n");
        var blind = Seed("blind.md", "one\n");
        var partial = Seed("partial.md", "one\ntwo\n");
        await Run(tools, "read_file", new { path = read });
        await Run(tools, "read_file", new { path = partial, limit = 1 });
        const string patch = """
            *** Begin Patch
            *** Update File: read.md
            @@
            -one
            +changed
            *** Update File: blind.md
            @@
            -one
            +changed
            *** Update File: partial.md
            @@
            -one
            +changed
            *** Add File: created.md
            +new
            *** End Patch
            """;
        var edited = await Run(tools, "patch", new { patch });
        Assert.True(edited.GetProperty("verified").GetBoolean());
        Assert.False((await Replace(tools, read)).IsError);
        Assert.False((await Replace(tools, "created.md")).IsError);
        await Blocked(tools, blind);
        await Blocked(tools, partial);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChainedMovesCarrySourceCoverageWithoutGrantingABlindRead(bool complete)
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var source = Seed("original.md", "one\ntwo\n");
        if (complete) await Run(tools, "read_file", new { path = source });
        const string patch = """
            *** Begin Patch
            *** Move File: original.md -> intermediate.md
            *** Update File: intermediate.md
            *** Move to: final.md
            @@
            -one
            +updated
            *** End Patch
            """;
        await Run(tools, "patch", new { patch });
        var path = Path.Join(Workspace, "final.md");
        Assert.Equal("updated\ntwo\n", File.ReadAllText(path));
        Assert.False(File.Exists(source));
        if (complete) Assert.False((await Replace(tools, path)).IsError);
        else await Blocked(tools, path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABlindOrStalePatchNeverAuthorizesAWiderWrite(bool batch)
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var path = Seed("stale.md", "one\ntwo\n");
        await Run(tools, "read_file", new { path });
        File.WriteAllText(path, "one\noutside edit\n");
        if (batch)
            await Run(tools, "patch", new { patch = "*** Begin Patch\n*** Update File: stale.md\n@@\n-one\n+updated\n*** End Patch" });
        else
            await Run(tools, "patch", new { path, old_string = "one", new_string = "updated" });
        await Blocked(tools, path);
        Assert.Equal("updated\noutside edit\n", File.ReadAllText(path));
    }
}
