using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class CheckpointTests : ToolFixture
{
    private static readonly ApprovalHandler Unexpected = (_, _) =>
        throw new Xunit.Sdk.XunitException("A restore should not have reached approval.");

    private static Task<JsonElement> Patch(WorkspaceTools tools, string path, string before, string after) =>
        Run(tools, "patch", new { path, old_string = before, new_string = after });

    [Fact]
    public async Task CheckpointsStayPrivateAndResetWhenTheChatCloses()
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await using var other = new WorkspaceTools(Home, Workspace, Allow);
        var path = Seed("notes.md", "confidential original");
        await Patch(tools, path, "original", "revised");
        var checkpoint = Assert.Single(tools.Checkpoints);
        Assert.Equal("notes.md", Assert.Single(checkpoint.Paths));
        Assert.DoesNotContain("confidential", JsonSerializer.Serialize(checkpoint));
        Assert.False(Directory.Exists(Home));
        Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(Workspace)));
        Assert.Empty(other.Checkpoints);
        Assert.True((await other.RestoreAsync(checkpoint.Id, Unexpected, Token)).IsError);
        Assert.True((await Call(tools, "rollback", new { checkpoint.Id })).IsError);
        Assert.True((await Call(tools, "undo", new { checkpoint.Id })).IsError);
        await tools.DisposeAsync();
        Assert.Empty(tools.Checkpoints);
        Assert.True((await tools.UndoAsync(Unexpected, Token)).IsError);
        Assert.Equal("confidential revised", File.ReadAllText(path));
    }

    [Fact]
    public async Task DeniedAndCancelledRestoresLeaveTheCreationAndHistoryIntact()
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var path = Path.Join(Workspace, "sub", "created.md");
        await Run(tools, "write_file", new { path, content = "new text" });
        var checkpoint = Assert.Single(tools.Checkpoints);
        var denied = await tools.UndoAsync((approval, _) =>
        {
            Assert.Equal("rollback", approval.ToolName);
            Assert.Contains("sub/created.md", approval.Details);
            Assert.Contains("-new text", approval.Details);
            return Task.FromResult(false);
        }, Token);
        Assert.True(denied.IsError);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.UndoAsync((_, _) =>
        {
            cts.Cancel();
            return Task.FromResult(true);
        }, cts.Token));
        Assert.Equal(checkpoint.Id, Assert.Single(tools.Checkpoints).Id);
        Assert.Equal("new text", File.ReadAllText(path));
        var accepted = await tools.UndoAsync(Allow, Token);
        Assert.False(accepted.IsError, accepted.Content);
        Assert.False(File.Exists(path));
        Assert.Empty(tools.Checkpoints);
        Assert.True((await tools.UndoAsync(Unexpected, Token)).IsError);
    }

    [Fact]
    public async Task WholeFileUndoRestoresTheOriginalBytesAndInvalidatesTheReceipt()
    {
        var path = Seed("source.ps1", "");
        File.WriteAllText(path, "old\r\nvalue\r\n", new UnicodeEncoding(true, true, true));
        var original = File.ReadAllBytes(path);
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Run(tools, "read_file", new { path });
        await Run(tools, "write_file", new { path, content = "new\n" });
        var result = await tools.UndoAsync(Allow, Token);
        Assert.False(result.IsError, result.Content);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.True((await Call(tools, "write_file", new { path, content = "stale" })).IsError);
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task MultiFileRollbackRestoresDeletedAndMovedFilesAfterOneDecision()
    {
        var file = Seed("code.sh", "first\r\nsecond\r\n");
        var notes = Seed("notes.md", "preserve");
        var created = Path.Join(Workspace, "created.md");
        var moved = Path.Join(Workspace, "script.sh");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, mode);
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        const string patch = """
            *** Begin Patch
            *** Update File: code.sh
            *** Move to: script.sh
            @@
            -second
            +changed
            *** Delete File: notes.md
            *** Add File: created.md
            +hello
            *** End Patch
            """;
        await Run(tools, "patch", new { patch });
        var checkpoint = Assert.Single(tools.Checkpoints);
        Assert.Equal(4, checkpoint.Paths.Count);
        Assert.False(File.Exists(file));
        Assert.False(File.Exists(notes));
        var prompts = new List<ApprovalRequest>();
        var result = await tools.RestoreAsync(checkpoint.Id, (request, _) =>
        {
            prompts.Add(request);
            return Task.FromResult(true);
        }, Token);
        Assert.False(result.IsError, result.Content);
        var prompt = Assert.Single(prompts);
        foreach (var target in checkpoint.Paths) Assert.Contains(target, prompt.Details);
        Assert.Equal("first\r\nsecond\r\n", File.ReadAllText(file));
        if (!OperatingSystem.IsWindows()) Assert.Equal(mode, File.GetUnixFileMode(file));
        Assert.Equal("preserve", File.ReadAllText(notes));
        Assert.False(File.Exists(created));
        Assert.False(File.Exists(moved));
    }

    [Fact]
    public async Task SelectingAnEarlierCheckpointRestoresOnlyItAndNewerEdits()
    {
        var file = Seed("notes.md", "zero");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Patch(tools, file, "zero", "one");
        await Patch(tools, file, "one", "two");
        var chosen = tools.Checkpoints[0];
        await Patch(tools, file, "two", "three");
        await Run(tools, "write_file", new { path = "another.md", content = "latest" });
        var result = await tools.RestoreAsync(chosen.Id, (request, _) =>
        {
            Assert.Contains("-three", request.Details);
            Assert.Contains("+one", request.Details);
            Assert.Contains("-latest", request.Details);
            return Task.FromResult(true);
        }, Token);
        Assert.False(result.IsError, result.Content);
        Assert.Equal("one", File.ReadAllText(file));
        Assert.False(File.Exists(Path.Join(Workspace, "another.md")));
        Assert.Single(tools.Checkpoints);
        Assert.False((await tools.UndoAsync(Allow, Token)).IsError);
        Assert.Equal("zero", File.ReadAllText(file));
    }

    [Fact]
    public async Task InterveningHandEditsBreakAChainOfOtherwiseValidCheckpoints()
    {
        var file = Seed("notes.md", "initial");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Patch(tools, file, "initial", "first");
        var earlier = tools.Checkpoints[0];
        File.WriteAllText(file, "manual");
        await Patch(tools, file, "manual", "second");
        var result = await tools.RestoreAsync(earlier.Id, Unexpected, Token);
        Assert.True(result.IsError);
        Assert.Contains("changed outside", result.Content);
        Assert.Equal("second", File.ReadAllText(file));
        Assert.Equal(2, tools.Checkpoints.Count);
        Assert.False((await tools.UndoAsync(Allow, Token)).IsError);
        Assert.Equal("manual", File.ReadAllText(file));
        Assert.True((await tools.UndoAsync(Unexpected, Token)).IsError);
    }

    [Fact]
    public async Task AnyConcurrentChangeDuringApprovalCancelsTheWholeRestore()
    {
        var first = Seed("first.md", "a");
        var second = Seed("second.md", "b");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Patch(tools, first, "a", "after");
        await Patch(tools, second, "b", "next");
        var result = await tools.RestoreAsync(tools.Checkpoints[^1].Id, (_, _) =>
        {
            File.WriteAllText(first, "manually changed");
            return Task.FromResult(true);
        }, Token);
        Assert.True(result.IsError);
        Assert.Contains("changed during review", result.Content);
        Assert.Equal("manually changed", File.ReadAllText(first));
        Assert.Equal("next", File.ReadAllText(second));
        Assert.Equal(2, tools.Checkpoints.Count);
        var stale = await tools.UndoAsync(async (_, _) =>
        {
            await Run(tools, "write_file", new { path = "new.md", content = "later edit" });
            return true;
        }, Token);
        Assert.True(stale.IsError);
        Assert.Equal("next", File.ReadAllText(second));
        Assert.Equal(3, tools.Checkpoints.Count);
    }

    [Fact]
    public async Task PermissionsAndPathPolicyAreCheckedDuringRestore()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Seed("notes.md", "before");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Patch(tools, path, "before", "after");
        File.SetUnixFileMode(path, File.GetUnixFileMode(path) ^ UnixFileMode.UserExecute);
        Assert.True((await tools.UndoAsync(Unexpected, Token)).IsError);
        File.SetUnixFileMode(path, File.GetUnixFileMode(path) ^ UnixFileMode.UserExecute);
        var other = Path.Join(Root, "other.md");
        var changed = await tools.UndoAsync((_, _) =>
        {
            File.Move(path, other);
            File.CreateSymbolicLink(path, other);
            return Task.FromResult(true);
        }, Token);
        Assert.True(changed.IsError);
        Assert.Equal("after", File.ReadAllText(other));
        Assert.Single(tools.Checkpoints);
    }

    [Fact]
    public async Task DisabledDeniedAndUnchangedEditsDoNotAddEntries()
    {
        var path = Seed("existing.md", "untouched");
        await using var disabled = new WorkspaceTools(Home, Workspace, Allow, checkpoints: false);
        await using var denied = new WorkspaceTools(Home, Workspace, Deny);
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Run(tools, "read_file", new { path });
        await Run(tools, "write_file", new { path, content = "untouched" });
        Assert.Empty(tools.Checkpoints);
        Assert.True((await Call(denied, "patch", new { path, old_string = "untouched", new_string = "no" })).IsError);
        Assert.Empty(denied.Checkpoints);
        await Patch(disabled, path, "untouched", "changed");
        Assert.Empty(disabled.Checkpoints);
        Assert.True((await disabled.UndoAsync(Unexpected, Token)).IsError);
    }

    [Fact]
    public async Task EvictsTheOldestCheckpointByCount()
    {
        var path = Seed("counter.md", "entry-0");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Patch(tools, path, "entry-0", "entry-1");
        var first = tools.Checkpoints[0];
        for (var i = 1; i < 21; i++)
            await Patch(tools, path, $"entry-{i}", $"entry-{i + 1}");
        Assert.Equal(20, tools.Checkpoints.Count);
        Assert.True((await tools.RestoreAsync(first.Id, Unexpected, Token)).IsError);
        Assert.False((await tools.RestoreAsync(tools.Checkpoints[^1].Id, Allow, Token)).IsError);
        Assert.Equal("entry-1", File.ReadAllText(path));
    }

    [Fact]
    public async Task EvictsOldSnapshotsWhenOriginalBytesExceedTheSessionBudget()
    {
        var path = Seed("large.md", "");
        File.WriteAllText(path, "entry-0\n1\n2\n3\n" + new string('z', 2_900_000), Encoding.Unicode);
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Patch(tools, path, "entry-0", "entry-1");
        var first = tools.Checkpoints[0];
        await Patch(tools, path, "entry-1", "entry-2");
        await Patch(tools, path, "entry-2", "entry-3");
        Assert.Equal(2, tools.Checkpoints.Count);
        Assert.DoesNotContain(first, tools.Checkpoints);
    }
}
