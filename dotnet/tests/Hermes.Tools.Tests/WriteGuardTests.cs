using System.Text;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class WriteGuardTests : ToolFixture
{
    private static readonly ApprovalHandler Unexpected = (_, _) =>
        throw new Xunit.Sdk.XunitException("A rejected edit reached approval.");

    [Theory]
    [InlineData("bad.json", """{"name": }""")]
    [InlineData("bad.JSON", """{"unfinished":""")]
    [InlineData("bad.json", """{"x": true,}""")]
    [InlineData("bad.json", "// comment\n{}")]
    [InlineData("bad.json", "")]
    [InlineData("bad.json", "[] []")]
    [InlineData("bad.json", """{"x": NaN}""")]
    [InlineData("bad.json", """{"x": Infinity}""")]
    [InlineData("bad.json", """{"x": -Infinity}""")]
    [InlineData("bad.yaml", "key: [\nother: first\n")]
    [InlineData("bad.YML", "key: 'broken\n")]
    public async Task BrokenDocumentsAreRejectedBeforeApprovalOrDirectoryCreation(string name, string content)
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Unexpected);
        var path = "new/" + name;
        var result = await Call(tools, "write_file", new { path, content });
        Assert.True(result.IsError);
        Assert.Contains(name, result.Content);
        Assert.False(Directory.Exists(Path.Join(Workspace, "new")));
        Assert.Empty(tools.Checkpoints);
    }

    [Theory]
    [InlineData("tag.yaml", "Bucket: !Ref MyBucket\n---\ntext: !Sub 'custom-bucket'\n")]
    [InlineData("alias.yml", "defaults: &defaults\n  port: 12\ncopy: *defaults\n")]
    [InlineData("scalar.yml", "hello")]
    [InlineData("empty.yaml", "")]
    [InlineData("comment.jsonc", "// comment\n{\"x\":true,}")]
    [InlineData("other.json5", "{color:'blue',}")]
    [InlineData("code.py", "def unfinished(:\n")]
    [InlineData("quoted.json", """{"a":"NaN","x":"\"Infinity\"","y":"-Infinity"}""")]
    [InlineData("value.json", "true")]
    [InlineData("keys.json", """{"n":1,"n":2}""")]
    public async Task SupportedDialectsAndUnrelatedExtensionsKeepTheirOriginalBytes(string path, string content)
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var result = await Run(tools, "write_file", new { path, content });
        Assert.True(result.GetProperty("verified").GetBoolean());
        Assert.Equal(Encoding.UTF8.GetBytes(content), File.ReadAllBytes(Path.Join(Workspace, path)));
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public async Task ExistingNonStandardNumbersCanSurviveAnUnrelatedEdit(string literal)
    {
        var path = Seed("settings.json", "{\"x\":" + literal + ", \"enabled\":false}");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Run(tools, "patch", new { path, old_string = "false", new_string = "true" });
        Assert.Equal("{\"x\":" + literal + ", \"enabled\":true}", File.ReadAllText(path));
        var invalid = await Call(tools, "patch", new { path, old_string = "true", new_string = literal });
        Assert.True(invalid.IsError);
        Assert.Single(tools.Checkpoints);
    }

    [Fact]
    public async Task AQuotedNaNDoesNotExemptANewNumberAndARejectedWriteInvalidatesTheRead()
    {
        var path = Seed("settings.json", """{"x":"NaN"}""");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Run(tools, "read_file", new { path });
        var result = await Call(tools, "write_file", new { path, content = """{"x":NaN}""" });
        Assert.True(result.IsError);
        Assert.Contains("NaN", result.Content);
        var retry = new { path, content = """{"x":null}""" };
        Assert.True((await Call(tools, "write_file", retry)).IsError);
        Assert.Equal("""{"x":"NaN"}""", File.ReadAllText(path));
        await Run(tools, "read_file", new { path });
        await Run(tools, "write_file", retry);
        Assert.Equal(retry.content, File.ReadAllText(path));
    }

    [Fact]
    public async Task SyntaxErrorsNeverEchoFileContentsOrSaveAnotherPartOfABatch()
    {
        var path = Seed("sample.json", """{"x":true}""");
        await using var tools = new WorkspaceTools(Home, Workspace, Unexpected);
        const string patch = """
            *** Begin Patch
            *** Add File: earlier.md
            +earlier
            *** Update File: sample.json
            @@
            -{"x":true}
            +{"x":private-example}
            *** End Patch
            """;
        var result = await Call(tools, "patch", new { patch });
        Assert.True(result.IsError);
        Assert.Contains("Invalid JSON", result.Content);
        Assert.DoesNotContain("private-example", result.Content);
        Assert.False(File.Exists(Path.Join(Workspace, "earlier.md")));
        Assert.Equal("""{"x":true}""", File.ReadAllText(path));
        Assert.Empty(tools.Checkpoints);
    }

    [Fact]
    public async Task ValidateTheFinalCompleteDocumentAcrossHunksAndPreserveByteOrderMarks()
    {
        var path = Seed("sample.json", "");
        var encoding = new UnicodeEncoding(false, true, true);
        File.WriteAllText(path, "{\r\n  \"value\": true\r\n}\r\n", encoding);
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        const string patch = """
            *** Begin Patch
            *** Update File: sample.json
            @@
            -{
            +[{
            @@
            -}
            +}]
            *** End Patch
            """;
        await Run(tools, "patch", new { patch });
        Assert.Equal(encoding.GetBytes("\uFEFF[{\r\n  \"value\": true\r\n}]\r\n"), File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("bad.docx")]
    [InlineData("bad.XLSM")]
    [InlineData("bad.pptx")]
    [InlineData("bad.ods")]
    [InlineData("bad.epub")]
    [InlineData("bad.rtf")]
    [InlineData("bad.db-wal")]
    [InlineData("bad.SQLITE-shm")]
    [InlineData("bad.sqlite3-journal")]
    public async Task TextCannotCreateAnOpaqueContainerOrSqliteSidecar(string path)
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Unexpected);
        Assert.True((await Call(tools, "write_file", new { path, content = "fake" })).IsError);
        var patch = $"*** Begin Patch\n*** Add File: {path}\n+fake\n*** End Patch";
        Assert.True((await Call(tools, "patch", new { patch })).IsError);
        Assert.False(File.Exists(Path.Join(Workspace, path)));
    }

    [Theory]
    [InlineData("example.db")]
    [InlineData("document.pdf")]
    [InlineData("image.PNG")]
    [InlineData("sample.zip")]
    public async Task ATextFixtureMayBeCreatedButNotOverwrittenUsingABinaryExtension(string path)
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Run(tools, "write_file", new { path, content = "fixture" });
        Assert.True((await Call(tools, "write_file", new { path, content = "outside" })).IsError);
        Assert.True((await Call(tools, "patch", new { path, old_string = "fixture", new_string = "changed" })).IsError);
        Assert.Equal("fixture", File.ReadAllText(Path.Join(Workspace, path)));
    }

    [Fact]
    public async Task ReplayedAndEditedReadDisplaysAreRejectedBeforeApproval()
    {
        var path = Seed("notes.md", "one\ntwo\n");
        await using var tools = new WorkspaceTools(Home, Workspace, Unexpected);
        var page = await Run(tools, "read_file", new { path });
        var display = page.GetProperty("content").GetString()!;
        Assert.True((await Call(tools, "write_file", new { path = "copy.md", content = display })).IsError);
        Assert.True((await Call(tools, "write_file", new { path, content = display.Replace("two", "second") })).IsError);
        Assert.False(File.Exists(Path.Join(Workspace, "copy.md")));
        Assert.Equal("one\ntwo\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task RealPipeSeparatedNumbersStayValidInNewAndExistingFiles()
    {
        var path = Seed("table.md", "1|first\n2|second\n");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Run(tools, "read_file", new { path });
        var content = "1|first\n2|updated\n";
        await Run(tools, "write_file", new { path, content });
        await Run(tools, "write_file", new { path = "other.md", content });
        Assert.Equal(content, File.ReadAllText(path));
        Assert.Equal(content, File.ReadAllText(Path.Join(Workspace, "other.md")));
    }
}
