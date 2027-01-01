using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class FileHistorySafetyTests : ToolFixture
{
    private static readonly ApprovalHandler Unexpected = (_, _) =>
        throw new Xunit.Sdk.XunitException("An unsafe copy should not reach approval.");

    private async Task<WorkspaceFileChange> Change(WorkspaceTools tools, string path)
    {
        await Run(tools, "patch", new { path, old_string = "old", new_string = "new" });
        return Assert.Single(tools.FileHistory(path));
    }

    [Theory]
    [InlineData("../outside.md")]
    [InlineData("dest/../copy.md")]
    [InlineData("source.md")]
    [InlineData("./source.md")]
    [InlineData("present.md")]
    [InlineData("folder")]
    [InlineData(".env")]
    [InlineData(".ssh/config")]
    [InlineData("backup.pem")]
    [InlineData(".git/config")]
    [InlineData("bad\u202e.md")]
    [InlineData("dir/")]
    [InlineData(".")]
    [InlineData("")]
    public async Task DestinationsMustBeNewAllowedWorkspaceFiles(string destination)
    {
        var path = Seed("source.md", "old");
        var present = Seed("present.md", "untouched");
        Directory.CreateDirectory(Path.Join(Workspace, "folder"));
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var change = await Change(tools, path);
        var result = await tools.SaveVersionAsync(change.CheckpointId, path, destination, Unexpected, Token);
        Assert.True(result.IsError);
        Assert.Equal("untouched", File.ReadAllText(present));
        Assert.Equal("new", File.ReadAllText(path));
        Assert.Single(tools.Checkpoints);
        Assert.Equal(2, Directory.GetFiles(Workspace, "*", SearchOption.AllDirectories).Length);
        Assert.False(File.Exists(Path.Join(Root, "outside.md")));
    }

    [Fact]
    public async Task AWorkspaceContainingTheProfilesTreeStillExcludesAllProfiles()
    {
        var path = Seed("source.md", "old");
        await using var tools = new WorkspaceTools(Home, Root, Allow);
        var change = await Change(tools, path);
        foreach (var target in new[] { Path.Join(Home, "copy.md"), "profiles/other/copy.md" })
            Assert.True((await tools.SaveVersionAsync(change.CheckpointId, path, target, Unexpected, Token)).IsError);
        Assert.False(Directory.Exists(Path.Join(Root, "profiles")));
    }

    [Fact]
    public async Task ArrivalOfAnUnrelatedDestinationDuringApprovalNeverOverwritesIt()
    {
        var path = Seed("source.md", "old");
        var target = Path.Join(Workspace, "copy.md");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var change = await Change(tools, path);
        var result = await tools.SaveVersionAsync(change.CheckpointId, path, target, (_, _) =>
        {
            File.WriteAllText(target, "unexpected arrival");
            return Task.FromResult(true);
        }, Token);
        Assert.True(result.IsError);
        Assert.Equal("unexpected arrival", File.ReadAllText(target));
        Assert.Equal("new", File.ReadAllText(path));
        Assert.Single(tools.Checkpoints);
    }

    [Theory]
    [InlineData("append")]
    [InlineData("undo")]
    [InlineData("dispose")]
    public async Task ChangedOrClosedHistoryInvalidatesThePendingCopy(string action)
    {
        var path = Seed("source.md", "old");
        var target = Path.Join(Workspace, "copy.md");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var change = await Change(tools, path);
        var result = await tools.SaveVersionAsync(change.CheckpointId, path, target, async (_, _) =>
        {
            if (action == "append")
                await Run(tools, "write_file", new { path = "another.md", content = "newer" });
            if (action == "undo")
                Assert.False((await tools.UndoAsync(Allow, Token)).IsError);
            if (action == "dispose")
                await tools.DisposeAsync();
            return true;
        }, Token);
        Assert.True(result.IsError);
        Assert.False(File.Exists(target));
        Assert.Equal(action == "undo" ? "old" : "new", File.ReadAllText(path));
        Assert.Equal(action == "append" ? 2 : 0, tools.FileHistory().Count);
    }

    [Fact]
    public async Task SymlinkSubstitutionDuringReviewCannotRedirectTheCopy()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Seed("source.md", "old");
        var elsewhere = Directory.CreateDirectory(Path.Join(Root, "outside"));
        var parent = Path.Join(Workspace, "new");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var change = await Change(tools, path);
        var result = await tools.SaveVersionAsync(change.CheckpointId, path, "new/copy.md", (_, _) =>
        {
            Directory.CreateSymbolicLink(parent, elsewhere.FullName);
            return Task.FromResult(true);
        }, Token);
        Assert.True(result.IsError);
        Assert.Empty(elsewhere.EnumerateFileSystemInfos());
        Assert.True((await tools.SaveVersionAsync(change.CheckpointId, path, "new/file.md", Unexpected, Token)).IsError);
        var outside = Path.Join(elsewhere.FullName, "other.md");
        File.Move(path, outside);
        File.CreateSymbolicLink(path, outside);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tools.InspectFileAsync(change.CheckpointId, path, Token));
        Assert.True((await tools.SaveVersionAsync(change.CheckpointId, path, "copy.md", Unexpected, Token)).IsError);
        Assert.Equal("new", File.ReadAllText(outside));
        Assert.False(File.Exists(Path.Join(Workspace, "copy.md")));
        Assert.Single(tools.Checkpoints);
    }

    [Fact]
    public async Task PermissionChangesAndMissingFilesInvalidateOnlyTheComparison()
    {
        var path = Seed("source.md", "old");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var change = await Change(tools, path);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) ^ UnixFileMode.UserExecute);
            var modified = await tools.InspectFileAsync(change.CheckpointId, path, Token);
            Assert.False(modified.AfterAvailable);
            Assert.Null(modified.Diff);
            Assert.Null(modified.AfterText);
            Assert.Equal("old", modified.BeforeText);
        }
        File.Delete(path);
        var unavailable = await tools.InspectFileAsync(change.CheckpointId, path, Token);
        Assert.False(unavailable.AfterAvailable);
        Assert.Null(unavailable.Diff);
        Assert.Null(unavailable.AfterText);
        Assert.Equal("old", unavailable.BeforeText);
        Assert.False((await tools.SaveVersionAsync(change.CheckpointId, path, "other.md", Allow, Token)).IsError);
        Assert.Equal("old", File.ReadAllText(Path.Join(Workspace, "other.md")));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task SavingACopyRespectsHistoryEvictionAndDoesNotMutateTheOriginal()
    {
        var path = Seed("source.md", "old");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var first = await Change(tools, path);
        for (var index = 0; index < 19; index++)
            await Run(tools, "write_file", new { path = $"item-{index}.md", content = "x" });
        Assert.Equal(20, tools.FileHistory().Count);
        Assert.False((await tools.SaveVersionAsync(first.CheckpointId, path, "copy.md", Allow, Token)).IsError);
        Assert.Equal(20, tools.FileHistory().Count);
        Assert.Empty(tools.FileHistory(path));
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.InspectFileAsync(first.CheckpointId, path, Token));
        Assert.True((await tools.SaveVersionAsync(first.CheckpointId, path, "duplicate.md", Unexpected, Token)).IsError);
        Assert.Equal("new", File.ReadAllText(path));
        Assert.Equal("old", File.ReadAllText(Path.Join(Workspace, "copy.md")));
        Assert.False((await tools.UndoAsync(Allow, Token)).IsError);
        Assert.False(File.Exists(Path.Join(Workspace, "copy.md")));
    }

    [Fact]
    public async Task AShortEditOfALargeFileCanBeInspectedWithoutBypassingTheCreationReviewLimit()
    {
        var original = "old\nline one\nline two\nline three\n" + new string('z', 300_000);
        var path = Seed("large.md", original);
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var change = await Change(tools, path);
        var version = await tools.InspectFileAsync(change.CheckpointId, path, Token);
        Assert.Equal(original, version.BeforeText);
        Assert.Contains("-old\n+new", version.Diff);
        Assert.True(version.AfterAvailable);
        var refused = await tools.SaveVersionAsync(change.CheckpointId, path, "copy.md", Unexpected, Token);
        Assert.True(refused.IsError);
        Assert.Contains("too large to review", refused.Content);
        Assert.False(File.Exists(Path.Join(Workspace, "copy.md")));
        Assert.Single(tools.Checkpoints);
        Assert.False((await tools.UndoAsync(Allow, Token)).IsError);
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public async Task DisabledCheckpointsExposeNoVersionOperations()
    {
        var path = Seed("source.md", "old");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow, checkpoints: false);
        await Run(tools, "patch", new { path, old_string = "old", new_string = "new" });
        Assert.Empty(tools.FileHistory());
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.InspectFileAsync("none", path, Token));
        Assert.True((await tools.SaveVersionAsync("none", path, "copy.md", Unexpected, Token)).IsError);
        Assert.False(File.Exists(Path.Join(Workspace, "copy.md")));
    }

    [Fact]
    public async Task TwoApprovedCopiesFromDifferentChatsCannotBothClaimTheSameDestination()
    {
        var firstPath = Seed("one.md", "old first");
        var secondPath = Seed("two.md", "old second");
        var target = Path.Join(Workspace, "copy.md");
        await using var first = new WorkspaceTools(Home, Workspace, Allow);
        await using var second = new WorkspaceTools(Home, Workspace, Allow);
        var firstChange = await Change(first, firstPath);
        var secondChange = await Change(second, secondPath);
        var reviewing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var approvals = 0;
        async Task<bool> WaitForBoth(ApprovalRequest request, CancellationToken token)
        {
            if (Interlocked.Increment(ref approvals) == 2) reviewing.SetResult();
            await reviewing.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            return true;
        }
        var results = await Task.WhenAll(
            first.SaveVersionAsync(firstChange.CheckpointId, firstPath, target, WaitForBoth, Token),
            second.SaveVersionAsync(secondChange.CheckpointId, secondPath, target, WaitForBoth, Token));
        Assert.Equal(2, approvals);
        Assert.Single(results, result => result.IsError);
        Assert.Equal(results[0].IsError ? "old second" : "old first", File.ReadAllText(target));
        Assert.Equal(3, first.Checkpoints.Count + second.Checkpoints.Count);
        Assert.Equal("new first", File.ReadAllText(firstPath));
        Assert.Equal("new second", File.ReadAllText(secondPath));
    }
}
