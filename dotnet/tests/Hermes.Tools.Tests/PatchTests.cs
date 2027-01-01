using System.Text;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class PatchTests : ToolFixture
{
    [Fact]
    public async Task ASecondFailedHunkCancelsTheWholeBatchBeforeApproval()
    {
        var first = Seed("first.md", "old\n");
        var second = Seed("second.md", "untouched\n");
        var tools = new WorkspaceTools(Home, Workspace, (_, _) => throw new Xunit.Sdk.XunitException("Invalid patch reached approval"));
        const string patch = """
            *** Begin Patch
            *** Update File: first.md
            @@
            -old
            +new
            *** Update File: second.md
            @@
            -wrong
            +other
            *** End Patch
            """;
        Assert.True((await Call(tools, "patch", new { patch })).IsError);
        Assert.Equal("old\n", File.ReadAllText(first));
        Assert.Equal("untouched\n", File.ReadAllText(second));
    }

    [Fact]
    public async Task AReviewedPatchCanCreateMoveUpdateAndDeleteInOneCall()
    {
        var original = Seed("first.md", "one\r\ntwo\r\nthree\r\n");
        var removed = Seed("remove.md", "gone");
        var receipts = new List<ApprovalRequest>();
        var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            receipts.Add(request);
            return Task.FromResult(true);
        });
        const string patch = """
            *** Begin Patch
            *** Move File: first.md -> folder/moved.md
            *** Update File: ./folder/moved.md
            @@
             one
            -two
            +new
             three
            *** Add File: create.md
            +new file
            +*** End Patch
            *** Delete File: remove.md
            *** End Patch
            """;
        var result = await Run(tools, "patch", new { patch });
        var approval = Assert.Single(receipts);
        Assert.Contains("+new", approval.Details);
        Assert.Contains("-gone", approval.Details);
        Assert.Contains("folder/moved.md", result.GetProperty("diff").GetString());
        Assert.False(File.Exists(original));
        Assert.False(File.Exists(removed));
        Assert.Equal("one\r\nnew\r\nthree\r\n", File.ReadAllText(Path.Join(Workspace, "folder", "moved.md")));
        Assert.Equal("new file\n*** End Patch", File.ReadAllText(Path.Join(Workspace, "create.md")));
    }

    [Fact]
    public async Task DestinationCollisionsAndMixedPatchShapesAreRejected()
    {
        var a = Seed("a.md", "first");
        var b = Seed("b.md", "second");
        var tools = new WorkspaceTools(Home, Workspace, Allow);
        foreach (var body in new[] { "*** Move File: a.md -> b.md", "*** Add File: a.md\n+oops", "*** Update File: b.md\n@@", "*** Add File: ../escape.md\n+oops" })
        {
            var result = await Call(tools, "patch", new { patch = $"*** Begin Patch\n{body}\n*** End Patch" });
            Assert.True(result.IsError);
        }
        var both = new { path = a, old_string = "first", new_string = "second", patch = "*** Begin Patch\n*** Delete File: b.md\n*** End Patch" };
        Assert.True((await Call(tools, "patch", both)).IsError);
        Assert.Equal("first", File.ReadAllText(a));
        Assert.Equal("second", File.ReadAllText(b));
        Assert.False(File.Exists(Path.Join(Root, "escape.md")));
    }

    [Fact]
    public async Task ASecondWriteFailureRestoresTheFirstFileAfterApproval()
    {
        var first = Seed("existing.md", "before\n");
        var blocking = Seed("occupied", "regular file");
        var approved = false;
        var tools = new WorkspaceTools(Home, Workspace, (_, _) =>
        {
            approved = true;
            return Task.FromResult(true);
        });
        const string patch = """
            *** Begin Patch
            *** Update File: existing.md
            @@
            -before
            +after
            *** Add File: occupied/child.md
            +blocked
            *** End Patch
            """;
        Assert.True((await Call(tools, "patch", new { patch })).IsError);
        Assert.True(approved);
        Assert.Equal("before\n", File.ReadAllText(first));
        Assert.Equal("regular file", File.ReadAllText(blocking));
    }

    [Fact]
    public async Task AChangedFileDuringApprovalBlocksEveryEdit()
    {
        var path = Seed("keep.md", "first");
        var tools = new WorkspaceTools(Home, Workspace, (_, _) =>
        {
            File.WriteAllText(path, "manual edit");
            return Task.FromResult(true);
        });
        const string patch = "*** Begin Patch\n*** Add File: new.md\n+planned\n*** Delete File: keep.md\n*** End Patch";
        Assert.True((await Call(tools, "patch", new { patch })).IsError);
        Assert.False(File.Exists(Path.Join(Workspace, "new.md")));
        Assert.Equal("manual edit", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WholeFileAndBothPatchFormsKeepMarkedUtf16(bool bigEndian)
    {
        var file = Seed("script.ps1", "");
        var encoding = new UnicodeEncoding(bigEndian, true, true);
        File.WriteAllText(file, "hello\r\nworld č\r\n", encoding);
        var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Run(tools, "read_file", new { path = file });
        await Run(tools, "patch", new { path = file, old_string = "hello", new_string = "héllo" });
        await Run(tools, "patch", new { patch = "*** Begin Patch\n*** Update File: script.ps1\n@@\n-world č\n+updated č\n*** End Patch" });
        Assert.Equal(encoding.GetBytes("\uFEFFhéllo\r\nupdated č\r\n"), File.ReadAllBytes(file));
        await Run(tools, "read_file", new { path = file });
        await Run(tools, "write_file", new { path = file, content = "č\nagain\n" });
        Assert.Equal(encoding.GetBytes("\uFEFFč\r\nagain\r\n"), File.ReadAllBytes(file));
    }

    [Fact]
    public async Task MixedLineEndingsAndContextWhitespaceSurviveHunks()
    {
        var file = Seed("mixed.md", "A  \nX\r\nX\nB\r\n");
        var tools = new WorkspaceTools(Home, Workspace, Allow);
        const string patch = "*** Begin Patch\n*** Update File: mixed.md\n@@\n A\n-X\n X\n B\n*** End Patch";
        await Run(tools, "patch", new { patch });
        Assert.Equal("A  \nX\nB\r\n", File.ReadAllText(file));
    }

    [Fact]
    public async Task ChangesBetweenMaskedValuesAreOmittedFromTheModelDiff()
    {
        var path = Seed("settings.ini", "password=first-example-value\n");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var result = await Run(tools, "patch", new { path, old_string = "first-example-value", new_string = "second-example-value" });
        Assert.Equal("[Edited text redacted.]", result.GetProperty("diff").GetString());
        Assert.Equal("password=second-example-value\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task ARemovedConfigurationValueNeverAppearsInTheModelDiff()
    {
        var path = Seed("settings.ini", "password=private-sample\n");
        var tools = new WorkspaceTools(Home, Workspace, Allow);
        var result = await Run(tools, "patch", new { path, old_string = "password=private-sample", new_string = "unset" });
        Assert.DoesNotContain("private-sample", result.GetProperty("diff").GetString());
    }
}
