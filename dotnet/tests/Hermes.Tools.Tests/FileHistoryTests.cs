using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class FileHistoryTests : ToolFixture
{
    private static readonly ApprovalHandler Unexpected = (_, _) =>
        throw new Xunit.Sdk.XunitException("This input should be rejected before requesting approval.");

    private static Task<JsonElement> Patch(WorkspaceTools tools, string path, string before, string after) =>
        Run(tools, "patch", new { path, old_string = before, new_string = after });

    [Fact]
    public async Task HistoryWalksEditsOfOneFileAndRebuildsTheAfterSideFromTheNextEdit()
    {
        var path = Seed("sub/source.md", "first\r\nline\r\n");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Patch(tools, path, "first", "second");
        var firstId = Assert.Single(tools.Checkpoints).Id;
        await Run(tools, "write_file", new { path = "other.md", content = "unrelated" });
        await Patch(tools, path, "second", "third");
        var latest = tools.Checkpoints[0];

        var versions = tools.FileHistory("sub/source.md");
        Assert.Equal(3, tools.FileHistory().Count);
        Assert.Equal([latest.Id, firstId], versions.Select(entry => entry.CheckpointId));
        Assert.Equal(versions, tools.FileHistory(path));
        Assert.Empty(tools.FileHistory("sub/missing.md"));
        Assert.All(versions, item =>
        {
            Assert.Equal("sub/source.md", item.Path);
            Assert.True(item.ExistedBefore);
            Assert.True(item.ExistsAfter);
        });
        Assert.Equal(latest.Description, versions[0].Description);
        Assert.Equal(latest.CreatedAt, versions[0].CreatedAt);
        var first = await tools.InspectFileAsync(firstId, versions[1].Path, Token);
        Assert.Equal(versions[1], first.Change);
        Assert.True(first.AfterAvailable);
        Assert.Equal("first\r\nline\r\n", first.BeforeText);
        Assert.Equal(Encoding.UTF8.GetByteCount(first.BeforeText!), first.Change.BeforeBytes);
        Assert.Equal("second\r\nline\r\n", first.AfterText);
        Assert.Contains("--- a/sub/source.md", first.Diff);
        Assert.Contains("-first\n+second", first.Diff);
        Assert.DoesNotContain("third", first.Diff);
        var last = await tools.InspectFileAsync(latest.Id, path, Token);
        Assert.True(last.AfterAvailable);
        Assert.Equal(first.AfterText, last.BeforeText);
        Assert.Equal("third\r\nline\r\n", last.AfterText);
        Assert.Contains("-second\n+third", last.Diff);
        Assert.Equal(3, tools.Checkpoints.Count);
        Assert.Equal("third\r\nline\r\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task InspectionRemainsPrivateToTheOperatorInTheOwningChat()
    {
        var path = Seed("source.md", "sensitive earlier text");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await using var other = new WorkspaceTools(Home, Workspace, Allow);
        await Patch(tools, path, "earlier", "later");
        var id = Assert.Single(tools.Checkpoints).Id;
        var version = await tools.InspectFileAsync(id, path, Token);
        Assert.Equal("sensitive earlier text", version.BeforeText);
        Assert.DoesNotContain("sensitive", version.ToString());
        Assert.DoesNotContain("sensitive", JsonSerializer.Serialize(version));
        Assert.DoesNotContain("sensitive", JsonSerializer.Serialize(tools.FileHistory()));
        Assert.DoesNotContain("sensitive", tools.BuildSystemPrompt());
        Assert.Empty(other.FileHistory());
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.InspectFileAsync(id, path, Token));
        Assert.True((await other.SaveVersionAsync(id, path, "wrong.md", Unexpected, Token)).IsError);
        foreach (var name in new[] { "file_history", "inspect_file", "save_version", "save_file_version", "rollback" })
        {
            Assert.DoesNotContain(tools.Definitions, definition => definition.Name == name);
            Assert.True((await Call(tools, name, new { id, path })).IsError);
        }
        Assert.True((await Call(tools, "write_file", new { path, content = "unexpected overwrite" })).IsError);
        Assert.False(File.Exists(Path.Join(Workspace, "wrong.md")));
        await tools.DisposeAsync();
        Assert.Empty(tools.FileHistory());
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.InspectFileAsync(id, path, Token));
        Assert.True((await tools.SaveVersionAsync(id, path, "after-close.md", Unexpected, Token)).IsError);
    }

    [Fact]
    public async Task MissingOrUnrelatedIdsAndPathsDoNotRevealAnEntry()
    {
        var path = Seed("first.md", "before");
        Seed("second.md", "private");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Patch(tools, path, "before", "after");
        var id = Assert.Single(tools.Checkpoints).Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.InspectFileAsync(id[..12], path, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.InspectFileAsync(id, "second.md", Token));
        Assert.True((await tools.SaveVersionAsync(id, "second.md", "other.md", Unexpected, Token)).IsError);
        await Assert.ThrowsAsync<ArgumentException>(() => tools.InspectFileAsync(id, "folder/../first.md", Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tools.InspectFileAsync(id, Path.Join(Root, "outside.md"), Token));
        Assert.True((await tools.SaveVersionAsync("missing", path, "copy.md", Unexpected, Token)).IsError);
        Assert.False(File.Exists(Path.Join(Workspace, "copy.md")));
    }

    [Fact]
    public async Task MultiFileChangesDistinguishAbsentEmptyMovedAndDeletedSides()
    {
        Seed("from.md", "moved\n");
        Seed("removed.md", "removed\n");
        Seed("empty.md", "");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        const string patch = """
            *** Begin Patch
            *** Update File: from.md
            *** Move to: to.md
            *** Delete File: removed.md
            *** Delete File: empty.md
            *** Add File: created.md
            +new
            *** End Patch
            """;
        await Run(tools, "patch", new { patch });
        var id = Assert.Single(tools.Checkpoints).Id;
        Assert.Equal(5, tools.FileHistory().Count);
        Assert.All(tools.FileHistory(), item => Assert.Equal(id, item.CheckpointId));
        var movedFrom = await tools.InspectFileAsync(id, "from.md", Token);
        var movedTo = await tools.InspectFileAsync(id, "to.md", Token);
        Assert.Equal("moved\n", movedFrom.BeforeText);
        Assert.Equal(movedFrom.BeforeText, movedTo.AfterText);
        Assert.Null(movedFrom.AfterText);
        Assert.Null(movedTo.BeforeText);
        var removed = await tools.InspectFileAsync(id, "removed.md", Token);
        Assert.True(removed.Change.ExistedBefore);
        Assert.False(removed.Change.ExistsAfter);
        Assert.True(removed.AfterAvailable);
        Assert.Null(removed.AfterText);
        Assert.Contains("+++ /dev/null", removed.Diff);
        Assert.Contains("-removed", removed.Diff);
        var empty = await tools.InspectFileAsync(id, "empty.md", Token);
        Assert.True(empty.Change.ExistedBefore);
        Assert.Equal(0, empty.Change.BeforeBytes);
        Assert.Equal("", empty.BeforeText);
        var created = await tools.InspectFileAsync(id, "created.md", Token);
        Assert.False(created.Change.ExistedBefore);
        Assert.True(created.Change.ExistsAfter);
        Assert.Null(created.Change.BeforeBytes);
        Assert.True(created.AfterAvailable);
        Assert.Null(created.BeforeText);
        Assert.Contains("--- /dev/null", created.Diff);
        Assert.Contains("+new", created.Diff);
        Assert.True((await tools.SaveVersionAsync(id, "created.md", "out.md", Unexpected, Token)).IsError);
        Assert.True((await tools.SaveVersionAsync(id, "removed.md", "removed.md", Unexpected, Token)).IsError);
        Assert.False((await tools.SaveVersionAsync(id, "empty.md", "blank.md", Allow, Token)).IsError);
        Assert.Empty(File.ReadAllBytes(Path.Join(Workspace, "blank.md")));
        Assert.False((await tools.SaveVersionAsync(id, "removed.md", "copy.md", Allow, Token)).IsError);
        Assert.Equal("removed\n", File.ReadAllText(Path.Join(Workspace, "copy.md")));
        Assert.False(File.Exists(Path.Join(Workspace, "removed.md")));
        Assert.False((await tools.RestoreAsync(id, Allow, Token)).IsError);
        Assert.Empty(tools.FileHistory());
        Assert.Equal("removed\n", File.ReadAllText(Path.Join(Workspace, "removed.md")));
        Assert.False(File.Exists(Path.Join(Workspace, "copy.md")));
    }

    [Fact]
    public async Task OutsideEditsAreNotSubstitutedForAfterTextEvenWhenTheFileIsEditedAgain()
    {
        var path = Seed("changes.md", "first");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Patch(tools, path, "first", "second");
        var id = Assert.Single(tools.Checkpoints).Id;
        File.WriteAllText(path, "manual change");
        var current = await tools.InspectFileAsync(id, path, Token);
        Assert.False(current.AfterAvailable);
        Assert.True(current.Change.ExistsAfter);
        Assert.Null(current.AfterText);
        Assert.Null(current.Diff);
        Assert.Equal("first", current.BeforeText);
        await Patch(tools, path, "manual change", "third");
        var saved = await tools.InspectFileAsync(id, path, Token);
        Assert.Equal(current, saved);
        var last = await tools.InspectFileAsync(tools.Checkpoints[0].Id, path, Token);
        Assert.Equal("manual change", last.BeforeText);
        Assert.Equal("third", last.AfterText);
        Assert.True(last.AfterAvailable);
        Assert.True((await tools.RestoreAsync(id, Unexpected, Token)).IsError);
        Assert.False((await tools.SaveVersionAsync(id, path, "first.md", Allow, Token)).IsError);
        Assert.Equal("first", File.ReadAllText(Path.Join(Workspace, "first.md")));
        Assert.Equal("third", File.ReadAllText(path));
    }

    [Fact]
    public async Task ApprovedCopyPreservesExactOriginalBytesAndCreatesItsOwnReversibleCheckpoint()
    {
        var path = Seed("source.ps1", "");
        var target = Path.Join(Workspace, "saved", "copy.ps1");
        File.WriteAllText(path, "old 🍏\r\nnext\r\n", new UnicodeEncoding(true, true, true));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var original = File.ReadAllBytes(path);
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Patch(tools, path, "old", "new");
        var edited = File.ReadAllBytes(path);
        var first = Assert.Single(tools.FileHistory());
        var decisions = 0;
        var result = await tools.SaveVersionAsync(first.CheckpointId, first.Path, "saved/copy.ps1", (request, _) =>
        {
            decisions++;
            Assert.Equal("save_version", request.ToolName);
            Assert.Contains(first.CheckpointId, request.Details);
            Assert.Contains(first.Path, request.Details);
            Assert.Contains(target, request.Details);
            Assert.Contains("+old 🍏", request.Details);
            Assert.Contains("accessible to workspace tools", request.Details);
            Assert.False(Directory.Exists(Path.GetDirectoryName(target)));
            return Task.FromResult(true);
        }, Token);
        Assert.False(result.IsError, result.Content);
        Assert.DoesNotContain("🍏", result.Content);
        Assert.Equal(1, decisions);
        Assert.Equal(edited, File.ReadAllBytes(path));
        Assert.Equal(original, File.ReadAllBytes(target));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(target));
        Assert.Equal(2, tools.Checkpoints.Count);
        var created = Assert.Single(tools.FileHistory(target));
        Assert.False(created.ExistedBefore);
        Assert.Equal("old 🍏\r\nnext\r\n", (await tools.InspectFileAsync(created.CheckpointId, target, Token)).AfterText);
        Assert.True((await Call(tools, "write_file", new { path = target, content = "unexpected overwrite" })).IsError);
        Assert.False((await tools.UndoAsync(Allow, Token)).IsError);
        Assert.False(File.Exists(target));
        Assert.Equal(edited, File.ReadAllBytes(path));
        Assert.Equal(first, Assert.Single(tools.FileHistory()));
        Assert.False((await tools.UndoAsync(Allow, Token)).IsError);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(tools.FileHistory());
    }

    [Fact]
    public async Task DenialOrCancellationBeforeCommitLeavesNoCopyOrSideEffects()
    {
        var path = Seed("source.md", "old");
        var target = Path.Join(Workspace, "declined", "copy.md");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        await Patch(tools, path, "old", "new");
        var id = Assert.Single(tools.Checkpoints).Id;
        Assert.True((await tools.SaveVersionAsync(id, path, target, Deny, Token)).IsError);
        Assert.True((await tools.SaveVersionAsync(id, path, target, null!, Token)).IsError);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.SaveVersionAsync(id, path, target, (_, _) =>
        {
            stop.Cancel();
            return Task.FromResult(true);
        }, stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.InspectFileAsync(id, path, stop.Token));
        Assert.False(Directory.Exists(Path.GetDirectoryName(target)));
        Assert.Equal("new", File.ReadAllText(path));
        Assert.Equal(id, Assert.Single(tools.Checkpoints).Id);
    }
}
