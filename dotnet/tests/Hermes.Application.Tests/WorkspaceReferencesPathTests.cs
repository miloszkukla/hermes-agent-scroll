using System.Text;

namespace Hermes.Application.Tests;

public sealed partial class WorkspaceReferencesTests
{
    [Theory]
    [InlineData("@folder")]
    [InlineData("@folder:")]
    [InlineData("@file")]
    [InlineData("@file:")]
    public async Task SuggestionsRespectAnExplicitKindAndPickDirectChildren(string word)
    {
        Put("readme.md");
        Put("docs/nested.md");
        Put("src/main.cs");
        Put(".env.example");
        string input = "Review " + word;
        var items = await Suggest(input);
        bool folders = word.StartsWith("@folder", StringComparison.Ordinal);
        Assert.Equal(folders ? ["docs/", "src/"] : new[] { "readme.md" }, items.Select(item => item.Display));
        foreach (var item in items)
        {
            Assert.Equal(folders ? "folder" : "file", item.Kind);
            Assert.Equal($"@{item.Kind}:{item.Display}", item.Text);
            Assert.Equal(7, item.Start);
            Assert.Equal(word.Length, item.Length);
            Assert.Equal(item.Display.TrimEnd('/'), Assert.Single((await Preview(item.Text)).References).Path);
        }
    }

    [Fact]
    public async Task BareMentionsSuggestByBasenameButOnlySelectedExplicitReferencesExpand()
    {
        Put("app/src/AppChrome.cs");
        Put("ui/ChromeAdapter.cs");
        Put("root.md");
        var item = Assert.Single(await Suggest("@acrm"));
        Assert.Equal("@file:app/src/AppChrome.cs", item.Text);
        Assert.Null(await _host.PreviewWorkspaceReferencesAsync(_id, "@acrm", token: Token));
        Assert.Equal("app/src/AppChrome.cs", Assert.Single(await Suggest("@appchrome")).Display);
        Assert.Equal("ui/ChromeAdapter.cs", Assert.Single(await Suggest("@file:ui/ch")).Display);
        Assert.Empty(await Suggest("mail@file:"));
        Assert.Empty(await Suggest("https://example.org/@path"));
        Assert.Empty(await Suggest("@file:../"));
        Assert.Empty(await Suggest("@folder:/"));
        Assert.Empty(await Suggest("topic @diff:1"));
        Assert.Empty(await Suggest("Hello @file:docs now"));
        Assert.Empty(await Suggest("@", -1));
        Assert.Empty(await Suggest("@", 5));
    }

    [Theory]
    [InlineData("Read @file:two")]
    [InlineData("Read @file:'two wo")]
    [InlineData("Read @file:\"two wo")]
    [InlineData("Read @file:`two wo")]
    public async Task SuggestionsRoundTripSpacesAndPreserveNeighboringText(string front)
    {
        Put("two words.txt", "a\nb\nc");
        var message = front + " please";
        var item = Assert.Single(await Suggest(message, front.Length));
        var replaced = message.Remove(item.Start, item.Length).Insert(item.Start, item.Text);
        Assert.Equal("Read @file:`two words.txt` please", replaced);
        var selected = Assert.Single((await Preview(replaced)).References);
        Assert.Equal("two words.txt", selected.Path);
    }

    [Fact]
    public async Task ReplacingAMidPathSuggestionPreservesItsLineRange()
    {
        Put("main.cs", "a\nb\nc");
        const string message = "Inspect @file:ma_old.cs:2-3, please";
        var item = Assert.Single(await Suggest(message, "Inspect @file:ma".Length));
        var replaced = message.Remove(item.Start, item.Length).Insert(item.Start, item.Text);
        Assert.Equal("Inspect @file:main.cs:2-3, please", replaced);
        Assert.Equal("b\nc", Assert.Single((await Preview(replaced)).References).Text);
    }

    [Fact]
    public async Task FolderListingUsesMetadataAndNestedIgnoreRulesWithoutReadingFileContents()
    {
        Put(".gitignore", "*.log\nskip/\nsrc/*.txt");
        Put("src/.gitignore", "!keep.txt");
        Put("src/keep.txt", "file content stays private");
        Put("src/readme.md", "further text");
        Put("src/hidden.txt");
        Put("src/build.log");
        Put("src/.hidden");
        Put("skip/inside.cs");
        Put("node_modules/tool.js");
        Put("src/nested/release.cs");
        var item = Assert.Single((await Preview("List @folder:src/")).References);
        Assert.Equal("folder", item.Kind);
        Assert.Equal("src", item.Path);
        Assert.Contains("src/keep.txt (26 bytes)", item.Text);
        Assert.Contains("src/nested/", item.Text);
        Assert.Contains("src/nested/release.cs", item.Text);
        Assert.DoesNotContain("file content stays private", item.Text);
        var top = (await Preview("@folder:./")).Expanded;
        foreach (var hidden in new[] { "hidden.txt", "build.log", ".hidden", ".gitignore", "skip/", "node_modules" })
        {
            Assert.DoesNotContain(hidden, top);
            Assert.DoesNotContain(hidden, item.Text);
        }
        foreach (var raw in new[] { "@file:src/hidden.txt", "@file:skip/inside.cs", "@folder:skip" })
            await Assert.ThrowsAsync<InvalidDataException>(() => Preview(raw));
        Assert.Equal(["src/keep.txt", "src/readme.md"], (await Suggest("@file:src/")).Select(row => row.Display));
        Assert.Equal("src/nested/", Assert.Single(await Suggest("@folder:src/")).Display);
    }

    [Fact]
    public async Task BadIgnoreRulesNeverWidenASearch()
    {
        Put("src/.gitignore", new string('x', 65_537));
        Put("src/avoid.txt");
        Assert.Empty(await Suggest("@file:src/"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Preview("@folder:src"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Preview("@file:src/avoid.txt"));
    }

    [Fact]
    public async Task ListingsAndSuggestionsStopAtTheirLimits()
    {
        for (int i = 0; i < 208; i++) Put($"file-{i:D3}.txt");
        var body = Assert.Single((await Preview("@folder:.")).References).Text.Split('\n');
        Assert.Equal(201, body.Length);
        Assert.Equal("[Listing limited]", body[^1]);
        Assert.Equal(20, (await Suggest("@file:")).Count);
    }

    [Fact]
    public async Task TraversalDepthIsVisibleAndQuotedCompletionNeverOverwritesAnotherLine()
    {
        Put(string.Join('/', Enumerable.Repeat("deep", 15)) + "/beyond.txt");
        Put("guide.txt");
        var listing = Assert.Single((await Preview("@folder:.")).References).Text;
        Assert.Contains("[Listing limited]", listing);
        Assert.DoesNotContain("beyond.txt", listing);
        Assert.Empty(await Suggest("@file:\"gui\nNext line\"", 10));
        Assert.Empty(await Suggest("@beyond"));
    }

    [Fact]
    public async Task WholeFilesAndRangesAreBoundedSeparately()
    {
        var path = Put("report.txt", new string('a', 1_000_000) + "\nchosen\r\nline 3\rnext\n" + new string('b', 5_000_000));
        Assert.Equal("chosen\r\nline 3\r", Assert.Single((await Preview("@file:report.txt:2-3")).References).Text);
        Assert.Equal("next\n", Assert.Single((await Preview("@file:report.txt:4")).References).Text);
        await Assert.ThrowsAsync<InvalidDataException>(() => Preview("@file:report.txt"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Preview("@file:report.txt:1"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Preview("@file:report.txt:7"));
        File.WriteAllText(path, new string('x', 8191) + "\r\nend", new UTF8Encoding(false));
        Assert.EndsWith("\r\n", Assert.Single((await Preview("@file:report.txt:1")).References).Text);
        Assert.Equal("end", Assert.Single((await Preview("@file:report.txt:2-99")).References).Text);
    }

    [Fact]
    public async Task ReferenceAndTokenBudgetsRejectOversizedSelectionsWithoutPartialExpansion()
    {
        Put("small.txt", "x");
        var sixteen = string.Join(' ', Enumerable.Repeat("@file:small.txt", 16));
        Assert.Equal(16, (await Preview(sixteen)).References.Count);
        await Assert.ThrowsAsync<InvalidDataException>(() => Preview(sixteen + " @file:small.txt"));
        Put("long.txt", new string('a', 5_000));
        _host.ConfigureTemporary(_host.Settings with { ContextWindow = 4096, OutputTokens = 512 });
        var large = await Preview("@file:long.txt");
        Assert.NotNull(large.Warning);
        Assert.Contains(large.Warning, large.Request.Details);
        await Assert.ThrowsAsync<InvalidDataException>(() => Preview("@file:long.txt @file:long.txt"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Preview(new string('x', 16_000) + " @file:long.txt"));
        _host.ConfigureTemporary(_host.Settings with { ContextWindow = 64_000 });
        Put("big.md", new string('書', 20_000));
        await Assert.ThrowsAsync<InvalidDataException>(() => Preview("@file:big.md @file:long.txt @file:long.txt"));
    }
}
