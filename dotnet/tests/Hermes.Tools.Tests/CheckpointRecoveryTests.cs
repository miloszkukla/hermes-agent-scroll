namespace Hermes.Tools.Tests;

public sealed class CheckpointRecoveryTests : ToolFixture
{
    [Fact]
    public async Task ARecoveredPatchCanStillBeInspectedAndUndone()
    {
        var path = Seed("notes.md", "old\n");
        var blocked = Seed("occupied", "untouched");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Run(tools, "patch", new { path, old_string = "old", new_string = "new" });
        var id = Assert.Single(tools.Checkpoints).Id;
        const string patch = """
            *** Begin Patch
            *** Update File: notes.md
            @@
            -new
            +interrupted
            *** Add File: occupied/child.md
            +blocked
            *** End Patch
            """;
        Assert.True((await Call(tools, "patch", new { patch })).IsError);
        Assert.Equal("new\n", File.ReadAllText(path));
        Assert.Equal("untouched", File.ReadAllText(blocked));
        Assert.Equal(id, Assert.Single(tools.Checkpoints).Id);
        Assert.True((await tools.InspectFileAsync(id, path, Token)).AfterAvailable);
        var undo = await tools.UndoAsync(Allow, Token);
        Assert.False(undo.IsError, undo.Content);
        Assert.Equal("old\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task AHistoryOnlyRestoreKeepsThePreviousCheckpointUsable()
    {
        var path = Seed("notes.md", "zero");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Run(tools, "patch", new { path, old_string = "zero", new_string = "one" });
        await Run(tools, "patch", new { path, old_string = "one", new_string = "two" });
        var id = tools.Checkpoints[0].Id;
        await Run(tools, "patch", new { path, old_string = "two", new_string = "one" });
        var before = FileAccessPolicy.Stamp(path);
        var result = await tools.RestoreAsync(id, Allow, Token);
        Assert.False(result.IsError, result.Content);
        Assert.Equal(before, FileAccessPolicy.Stamp(path));
        Assert.Equal("one", File.ReadAllText(path));
        Assert.Single(tools.Checkpoints);
        Assert.False((await tools.UndoAsync(Allow, Token)).IsError);
        Assert.Equal("zero", File.ReadAllText(path));
    }

    [Fact]
    public void StagedReplacementChecksTheDestinationAgainAfterTheFlush()
    {
        var path = Seed("notes.md", "initial");
        var policy = new FileAccessPolicy(Workspace);
        var error = Assert.Throws<IOException>(() =>
        {
            policy.WriteAtomic(path, "agent"u8, replace: true, mode: null, beforePublish: () =>
            {
                var stage = Assert.Single(Directory.GetFiles(Workspace, ".hermes-tmp-*"));
                Assert.Equal("agent", File.ReadAllText(stage));
                File.Move(Seed("hand.md", "manual edit"), path, overwrite: true);
            });
        });
        Assert.Contains("destination changed", error.Message);
        Assert.Equal("manual edit", File.ReadAllText(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Workspace)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnAlteredStagingFileIsNeitherPublishedNorRemoved(bool replace)
    {
        var path = Seed("notes.md", "initial");
        var policy = new FileAccessPolicy(Workspace);
        var error = Assert.Throws<IOException>(() =>
        {
            policy.WriteAtomic(path, "agent"u8, replace: true, mode: null, beforePublish: () =>
            {
                var stage = Assert.Single(Directory.GetFiles(Workspace, ".hermes-tmp-*"));
                if (replace)
                    File.Move(Seed("hand.md", "manual edit"), stage, overwrite: true);
                else
                {
                    File.WriteAllText(stage, "manual edit");
                    File.SetLastWriteTimeUtc(stage, DateTime.UtcNow.AddMinutes(-5));
                }
            });
        });
        Assert.Contains("staged file changed", error.Message);
        Assert.Equal("initial", File.ReadAllText(path));
        Assert.Equal("manual edit", File.ReadAllText(Assert.Single(Directory.GetFiles(Workspace, ".hermes-tmp-*"))));
    }

    [Fact]
    public void FailedRecoveryContinuesWithEarlierIndependentWritesAndRetainsTheCause()
    {
        var policy = new FileAccessPolicy(Workspace);
        var first = Seed("notes.md", "staged");
        var later = Seed("extra.md", "staged");
        var original = new IOException("fixture interrupted");
        var recover = new Stack<Action>();
        recover.Push(() => policy.WriteAtomic(first, "recovered"u8, replace: true));
        recover.Push(() => policy.WriteAtomic(".env", "blocked"u8, replace: false));
        recover.Push(() => throw new IOException("another path changed"));
        recover.Push(() => File.Delete(later));
        var error = Assert.Throws<IOException>(() => WorkspaceFiles.RecoverWrites(recover, original));
        Assert.Same(original, error.InnerException);
        Assert.Contains("2 failed", error.Message);
        Assert.Contains("Inspect", error.Message);
        Assert.Empty(recover);
        Assert.Equal("recovered", File.ReadAllText(first));
        Assert.False(File.Exists(later));
        Assert.False(File.Exists(Path.Join(Workspace, ".env")));
    }
}
