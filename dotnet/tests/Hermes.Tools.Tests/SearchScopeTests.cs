using System.Text.Json;

namespace Hermes.Tools.Tests;

public sealed class SearchScopeTests : ToolFixture
{
    private static string[] Paths(JsonElement result)
    {
        if (!result.TryGetProperty("files", out var paths)) return [];
        return paths.EnumerateArray().Select(p => p.GetString()!).Order(StringComparer.Ordinal).ToArray();
    }

    private static async Task<string[]> Names(WorkspaceTools tools, string pattern, string path = ".") =>
        Paths(await Run(tools, "search_files", new { target = "files", pattern, path }));

    private void Tree()
    {
        foreach (var path in new[]
        {
            "App.cs", "src/App.cs", "src/Algo.cs", "src/deep/Child.cs", "src/deep/more/Further.cs",
            "src/view.axaml", "other/src/Else.cs", "src/.private/Hidden.cs", "src/.hidden.cs", ".notes/Secret.cs"
        })
            Seed(path, "match\n");
    }

    [Theory]
    [InlineData("src/*.cs", "src/Algo.cs src/App.cs")]
    [InlineData("src/**/*.cs", "src/Algo.cs src/App.cs src/deep/Child.cs src/deep/more/Further.cs")]
    [InlineData("**/src/*.cs", "other/src/Else.cs src/Algo.cs src/App.cs")]
    [InlineData("**/deep/**/Child.cs", "src/deep/Child.cs")]
    [InlineData("src/deep/*/*.cs", "src/deep/more/Further.cs")]
    [InlineData("**/A??.cs", "App.cs src/App.cs")]
    [InlineData("/App.cs", "App.cs")]
    [InlineData("./*.cs", "App.cs")]
    [InlineData("src/[A-Z]pp.cs", "src/App.cs")]
    [InlineData("src/[!A]*.cs", "")]
    [InlineData("src/[A]*.{cs,axaml}", "src/Algo.cs src/App.cs")]
    [InlineData("src/*.{cs,axaml}", "src/Algo.cs src/App.cs src/view.axaml")]
    [InlineData("**/*.cs", "App.cs other/src/Else.cs src/Algo.cs src/App.cs src/deep/Child.cs src/deep/more/Further.cs")]
    public async Task FilenameAndContentGlobsRespectSegmentBoundaries(string glob, string expected)
    {
        Tree();
        await using var tools = new WorkspaceTools(Home, Workspace);
        var wanted = expected.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(wanted, await Names(tools, glob));
        var contents = await Run(tools, "search_files", new { pattern = "match", file_glob = glob, output_mode = "files_only" });
        Assert.Equal(wanted, Paths(contents));
    }

    [Fact]
    public async Task ASubrootAnchorsPatternsButKeepsWorkspaceRelativeResults()
    {
        Tree();
        await using var tools = new WorkspaceTools(Home, Workspace);
        Assert.Equal(["src/Algo.cs", "src/App.cs"], await Names(tools, "./*.cs", "src/"));
        Assert.Equal(["src/deep/Child.cs"], await Names(tools, "deep/*.cs", "src"));
        Assert.Equal(["src/deep/Child.cs", "src/deep/more/Further.cs"], await Names(tools, "deep/**/*.cs", "./src/"));
        Assert.Equal(["src/deep/Child.cs"], await Names(tools, "*.cs", "src/deep/Child.cs"));
        Assert.Equal(["src/deep/Child.cs"], await Names(tools, "src/deep/*.cs", "src/deep/Child.cs"));
    }

    [Fact]
    public async Task TrailingSlashesFindDirectoriesIncludingEmptyOnesAndExcludeSameNamedFiles()
    {
        Directory.CreateDirectory(Path.Join(Workspace, "src", "empty"));
        Directory.CreateDirectory(Path.Join(Workspace, "src", "nested", "empty"));
        Seed("other/empty", "match");
        await using var tools = new WorkspaceTools(Home, Workspace);
        Assert.Equal(["src/empty", "src/nested/empty"], await Names(tools, "empty/"));
        Assert.Equal(["other/empty", "src/empty", "src/nested/empty"], await Names(tools, "empty"));
        Assert.Equal(["src/empty"], await Names(tools, "src/empty/"));
        Assert.Equal(["src/empty", "src/nested", "src/nested/empty"], await Names(tools, "src/**/"));
        Assert.Equal(["src/empty", "src/nested/empty"], await Names(tools, "src/**/empty/"));
        Assert.Equal(["src/nested/empty"], await Names(tools, "*/empty/", "src/"));
        Assert.Empty(await Names(tools, "src/", "src/"));
        Assert.True((await Call(tools, "search_files", new { pattern = "match", file_glob = "src/" })).IsError);
    }

    [Fact]
    public async Task BroadSearchNeverScansDotFoldersButSafeExplicitRootsStillWork()
    {
        Seed(".notes/front.md", "concealed");
        Seed(".notes/.nested/deep.md", "concealed");
        Seed("ordinary/.settings", "concealed");
        Seed(".config/options.md", "concealed");
        Seed("node_modules/vendor.md", "concealed");
        await using var tools = new WorkspaceTools(Home, Workspace);
        var broad = await Run(tools, "search_files", new { pattern = "concealed" });
        Assert.Equal(0, broad.GetProperty("total_count").GetInt32());
        Assert.Contains("excluded", broad.GetProperty("warning").GetString());
        Assert.DoesNotContain("front.md", broad.GetRawText());
        Assert.Empty(await Names(tools, ".notes/*.md"));
        Assert.Equal([".notes/front.md"], await Names(tools, "*.md", ".notes/"));
        Assert.Equal([".notes/.nested/deep.md"], await Names(tools, "*.md", ".notes/.nested"));
        Assert.Equal(["node_modules/vendor.md"], await Names(tools, "*.md", "node_modules/"));
        var explicitFile = await Run(tools, "search_files", new { path = "ordinary/.settings", pattern = "concealed" });
        Assert.Equal(1, explicitFile.GetProperty("total_count").GetInt32());
    }

    [Fact]
    public async Task IgnorePatternsStayRelativeToTheDeclaringDirectory()
    {
        Seed(".gitignore", "/build/\n*.temp\n!keep.temp\n/src/*/excluded.md\n**/cache/\n");
        Seed("src/.gitignore", "/ignored.md\n!local.temp\nnested/old.*\n");
        foreach (var path in new[]
        {
            "build/root.md", "src/build/local.md", "src/ignored.md", "src/nested/ignored.md", "src/nested/excluded.md",
            "src/nested/deeper/excluded.md", "src/nested/old.md", "src/nested/cache/a.md", "src/cache/b.md",
            "src/keep.temp", "src/local.temp", "src/skipped.temp", "src/nested/unwanted.temp"
        })
            Seed(path, "match");
        await using var tools = new WorkspaceTools(Home, Workspace);
        string[] wanted = ["src/build/local.md", "src/nested/deeper/excluded.md", "src/nested/ignored.md"];
        Assert.Equal(wanted, await Names(tools, "*.md"));
        Assert.Equal(wanted, await Names(tools, "*.md", "src/"));
        Assert.Equal(["src/keep.temp", "src/local.temp"], await Names(tools, "*.temp", "src/"));
        Assert.Equal(["src/skipped.temp"], await Names(tools, "*.temp", "src/skipped.temp"));
        Assert.Equal(["build/root.md"], await Names(tools, "*.md", "build/"));
    }

    [Fact]
    public async Task EscapedCommentsNegationsAndWildcardCharactersStayLiteral()
    {
        Seed(".gitignore", "# a comment\n\\!ignore.md\n\\#ignore.md\na[0-9].md\n");
        foreach (var path in new[] { "!ignore.md", "#ignore.md", "a7.md", "a[7].md", "normal.md" })
            Seed(path, "text");
        await using var tools = new WorkspaceTools(Home, Workspace);
        Assert.Equal(["a[7].md", "normal.md"], await Names(tools, "*.md"));
        Assert.Equal(["a[7].md"], await Names(tools, @"a\[7\].md"));
    }

    [Theory]
    [InlineData("../*.cs")]
    [InlineData("src//*.cs")]
    [InlineData("src/[a-z.cs")]
    [InlineData("[z-a]*.cs")]
    [InlineData("*.{a,b,c,d,e,f,g,h,i,j,k,l,m,n,o,p,q}")]
    public async Task MalformedAndUnboundedPatternsNeverFallBackToABroaderSearch(string pattern)
    {
        Tree();
        await using var tools = new WorkspaceTools(Home, Workspace);
        Assert.True((await Call(tools, "search_files", new { pattern, target = "files" })).IsError);
        Assert.True((await Call(tools, "search_files", new { pattern = "match", file_glob = pattern })).IsError);
    }

    [Fact]
    public async Task BadIgnoreFilesSkipOnlyTheAffectedSubtrees()
    {
        Seed("top.md", "match");
        Seed("excessive/.gitignore", string.Join('\n', Enumerable.Repeat("*.tmp", 513)));
        Seed("excessive/cache.md", "match");
        Seed("huge/.gitignore", new string('a', 65_537));
        Seed("huge/cache.md", "match");
        Seed("malformed/.gitignore", "[unclosed");
        Seed("malformed/cache.md", "match");
        await using var tools = new WorkspaceTools(Home, Workspace);
        var response = await Run(tools, "search_files", new { pattern = "match", output_mode = "files_only" });
        Assert.Equal(["top.md"], Paths(response));
        Assert.Contains("Skipped 3 folders", response.GetProperty("warning").GetString());
        Assert.Empty(await Names(tools, "*.md", "malformed/"));
    }

    [Fact]
    public async Task ALinkedIgnoreFileCannotChangeTheScopeOrDiscloseAnExternalRule()
    {
        if (OperatingSystem.IsWindows()) return;
        var external = Path.Join(Root, "rules");
        File.WriteAllText(external, "!private-sample.md");
        Seed("top.md", "match");
        Seed("child/private-sample.md", "match");
        File.CreateSymbolicLink(Path.Join(Workspace, "child", ".gitignore"), external);
        Directory.CreateSymbolicLink(Path.Join(Workspace, "outside"), Root);
        await using var tools = new WorkspaceTools(Home, Workspace);
        var result = await Run(tools, "search_files", new { pattern = "match", output_mode = "files_only" });
        Assert.Equal(["top.md"], Paths(result));
        Assert.DoesNotContain("private-sample", result.GetRawText());
        Assert.Contains("Skipped 1 folder", result.GetProperty("warning").GetString());
        Assert.True((await Call(tools, "search_files", new { pattern = "match", path = "outside/" })).IsError);
    }

    [Fact]
    public async Task ModifiedOrderAndOffsetsApplyToFilesAndDirectoriesTogether()
    {
        var first = Seed("first.md", "older");
        var middle = Directory.CreateDirectory(Path.Join(Workspace, "empty"));
        var last = Seed("last.md", "newer");
        var time = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(first, time);
        Directory.SetLastWriteTimeUtc(middle.FullName, time.AddMinutes(1));
        File.SetLastWriteTimeUtc(last, time.AddMinutes(2));
        await using var tools = new WorkspaceTools(Home, Workspace);
        foreach (var (offset, expected) in new[] { (0, "last.md"), (1, "empty"), (2, "first.md") })
        {
            var result = await Run(tools, "search_files", new
            {
                pattern = "*", target = "files", order = "modified", offset, limit = 1
            });
            Assert.Equal(expected, Assert.Single(Paths(result)));
            Assert.Equal(offset < 2, result.GetProperty("truncated").GetBoolean());
        }
    }

    [Theory]
    [InlineData("../")]
    [InlineData(".env")]
    [InlineData(".env.local")]
    [InlineData(".git/")]
    [InlineData(".ssh/")]
    [InlineData(".aws/")]
    [InlineData("profiles/default/")]
    [InlineData("profiles/other/")]
    public async Task ExplicitRootsAndGlobsDoNotOverrideWorkspaceAndProfileRules(string path)
    {
        var home = Path.Join(Workspace, "profiles", "default");
        Seed("profiles/default/secret.md", "private");
        Seed("profiles/other/secret.md", "private");
        Seed(".env", "private");
        Seed(".env.local", "private");
        Seed(".git/info", "private");
        Seed(".ssh/id_rsa", "private");
        Seed(".aws/config", "private");
        await using var tools = new WorkspaceTools(home, Workspace);
        Assert.True((await Call(tools, "search_files", new { path, pattern = "private" })).IsError);
        Assert.True((await Call(tools, "search_files", new { path, target = "files", pattern = "**" })).IsError);
        Assert.Empty(await Names(tools, "**"));
    }
}
