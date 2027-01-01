using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class CheckpointConflictTests : ToolFixture
{
    private static readonly ApprovalHandler Unexpected = (_, _) =>
        throw new Xunit.Sdk.XunitException("The conflict should be caught before approval.");

    private static async Task Patch(WorkspaceTools tools, string path, string before, string after) =>
        await Run(tools, "patch", new { path, old_string = before, new_string = after });

    private static void ReplaceIdentically(string path)
    {
        var copy = path + ".replacement";
        File.Copy(path, copy);
        File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(path));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(copy, File.GetUnixFileMode(path));
        File.Move(copy, path, overwrite: true);
    }

    [Fact]
    public async Task RevertingAnotherChatsEditDoesNotGiveTheFirstChatOwnershipOfTheReplacement()
    {
        await using var first = new WorkspaceTools(Home, Workspace, Allow);
        await using var second = new WorkspaceTools(Home, Workspace, Allow);
        var path = Path.Join(Workspace, "notes.md");
        await Run(first, "write_file", new { path, content = "first" });
        await Patch(second, path, "first", "second");
        Assert.False((await second.UndoAsync(Allow, Token)).IsError);
        var result = await first.UndoAsync(Unexpected, Token);
        Assert.True(result.IsError);
        Assert.Contains("changed outside", result.Content);
        Assert.Equal("first", File.ReadAllText(path));
        var entry = Assert.Single(first.Checkpoints);
        Assert.False((await first.InspectFileAsync(entry.Id, path, Token)).AfterAvailable);
        Assert.Empty(second.Checkpoints);
    }

    [Fact]
    public async Task AHandReplacementBreaksTheChainEvenWhenContentPermissionsAndTimestampAgree()
    {
        var path = Seed("notes.md", "old");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Patch(tools, path, "old", "new");
        var entry = Assert.Single(tools.Checkpoints);
        ReplaceIdentically(path);
        await Patch(tools, path, "new", "latest");
        Assert.True((await tools.RestoreAsync(entry.Id, Unexpected, Token)).IsError);
        Assert.Equal("latest", File.ReadAllText(path));
        Assert.False((await tools.InspectFileAsync(entry.Id, path, Token)).AfterAvailable);
        Assert.False((await tools.UndoAsync(Allow, Token)).IsError);
        Assert.True((await tools.UndoAsync(Unexpected, Token)).IsError);
        Assert.Equal("new", File.ReadAllText(path));
        Assert.False((await tools.SaveVersionAsync(entry.Id, path, "copy.md", Allow, Token)).IsError);
        Assert.Equal("old", File.ReadAllText(Path.Join(Workspace, "copy.md")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdentityAndModificationTimeAreRecheckedAcrossApproval(bool replace)
    {
        var path = Seed("notes.md", "before");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Patch(tools, path, "before", "after");
        var result = await tools.UndoAsync((_, _) =>
        {
            if (replace) ReplaceIdentically(path);
            else File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(-5));
            return Task.FromResult(true);
        }, Token);
        Assert.True(result.IsError);
        Assert.Contains("changed during review", result.Content);
        Assert.Single(tools.Checkpoints);
        Assert.Equal("after", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("patch")]
    [InlineData("write_file")]
    [InlineData("delete")]
    public async Task AnApprovedEditCannotReplaceOrDeleteASubstitutedFile(string action)
    {
        var path = Seed("notes.md", "original");
        await using var tools = new WorkspaceTools(Home, Workspace, (_, _) =>
        {
            ReplaceIdentically(path);
            return Task.FromResult(true);
        });
        await Run(tools, "read_file", new { path });
        var result = action switch
        {
            "patch" => await Call(tools, "patch", new { path, old_string = "original", new_string = "modified" }),
            "delete" => await Call(tools, "patch", new { patch = "*** Begin Patch\n*** Delete File: notes.md\n*** End Patch" }),
            _ => await Call(tools, "write_file", new { path, content = "replacement" })
        };
        Assert.True(result.IsError);
        Assert.Contains("changed", result.Content);
        Assert.Empty(tools.Checkpoints);
        Assert.Equal("original", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeletedFileDoesNotReappearInAMissingOrReplacedFolder(bool root)
    {
        var path = Seed("sub/notes.md", "before");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Run(tools, "patch", new { patch = "*** Begin Patch\n*** Delete File: sub/notes.md\n*** End Patch" });
        var parent = root ? Workspace : Path.GetDirectoryName(path)!;
        var original = Path.Join(Root, "original");
        Directory.Move(parent, original);
        Assert.True((await tools.UndoAsync(Unexpected, Token)).IsError);
        Assert.False(Directory.Exists(parent));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Assert.True((await tools.UndoAsync(Unexpected, Token)).IsError);
        Assert.False(File.Exists(path));
        Assert.Single(tools.Checkpoints);
        Directory.Delete(parent, recursive: true);
        Directory.Move(original, parent);
        Assert.False((await tools.UndoAsync(Allow, Token)).IsError);
        Assert.Equal("before", File.ReadAllText(path));
    }

    [Fact]
    public async Task LinkingAnAncestorToTheOriginalWorkspaceCannotRedirectUndo()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Seed("sub/project/file.md", "old");
        await using var tools = new WorkspaceTools(Home, Path.GetDirectoryName(path)!, Allow);
        await Patch(tools, path, "old", "new");
        var parent = Path.Join(Workspace, "sub");
        var outside = Path.Join(Root, "outside");
        var result = await tools.UndoAsync((_, _) =>
        {
            Directory.Move(parent, outside);
            Directory.CreateSymbolicLink(parent, outside);
            return Task.FromResult(true);
        }, Token);
        Assert.True(result.IsError);
        Assert.True((await tools.UndoAsync(Unexpected, Token)).IsError);
        Assert.Single(tools.Checkpoints);
        Assert.Equal("new", File.ReadAllText(Path.Join(outside, "project", "file.md")));
    }

    [Fact]
    public async Task SavingAnEarlierVersionRefusesASwappedDestinationDirectory()
    {
        var path = Seed("notes.md", "before");
        var folder = Directory.CreateDirectory(Path.Join(Workspace, "copies")).FullName;
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Patch(tools, path, "before", "after");
        var entry = Assert.Single(tools.Checkpoints);
        var result = await tools.SaveVersionAsync(entry.Id, path, "copies/earlier.md", (_, _) =>
        {
            Directory.Move(folder, Path.Join(Root, "original"));
            Directory.CreateDirectory(folder);
            return Task.FromResult(true);
        }, Token);
        Assert.True(result.IsError);
        Assert.Empty(Directory.GetFiles(folder));
        Assert.Single(tools.Checkpoints);
        Assert.Equal("after", File.ReadAllText(path));
    }
}
