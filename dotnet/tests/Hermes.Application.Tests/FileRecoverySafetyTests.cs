using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private static Task<bool> NoRecoveryReview(ApprovalRequest request, CancellationToken token) =>
        throw new InvalidOperationException("Unexpected file recovery review.");

    [Fact]
    public async Task FileRecoveryRefusesNewFilesAndOversizeVersionsWithoutReview()
    {
        RequestTool("write_file", """{"path":"absent.md","content":"new"}""");
        string id = _host.CreateChat(workspace: _workspace).Id;
        await _host.SendAsync(id, "create", new(Approve: Allow), cancellationToken: Token);
        var created = Assert.Single(_host.FileHistory(id));
        var absent = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.RetainVersionAsync(id, created.CheckpointId, "absent.md", NoRecoveryReview, Token));
        Assert.Contains("no earlier contents", absent.Message);
        var (chat, checkpoint) = await RecoveryEdit(content: new string('a', 65_536) + "\n" + Original);
        var large = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.RetainVersionAsync(chat, checkpoint, RecoveryPath, NoRecoveryReview, Token));
        Assert.Contains("too large", large.Message);
        Assert.Empty(_host.RetainedVersions(chat));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("queue")]
    [InlineData("archive")]
    [InlineData("pause")]
    [InlineData("settings")]
    [InlineData("tools")]
    [InlineData("cancel")]
    public async Task FileRecoveryStaleRetentionCannotPersistAnyBytes(string kind)
    {
        var (chat, checkpoint) = await RecoveryEdit();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var failure = await Record.ExceptionAsync(() => _host.RetainVersionAsync(chat, checkpoint, RecoveryPath, (_, _) =>
        {
            switch (kind)
            {
                case "owner": _host.Store.Delete(chat); break;
                case "queue": _host.Store.EnqueueInput(chat, "next", []); break;
                case "archive": _host.Store.Archive(chat, true); break;
                case "pause": _host.Pause.Engage(); break;
                case "settings": _profile.Save(_profile.Load() with { Access = AccessMode.ReadOnly }); break;
                case "tools": _host.ReleaseChat(chat); break;
                case "cancel": cancel.Cancel(); break;
            }
            return Task.FromResult(true);
        }, cancel.Token));
        Assert.NotNull(failure);
        if (kind == "cancel") Assert.IsAssignableFrom<OperationCanceledException>(failure);
        if (kind == "owner") Assert.Null(_host.Store.Get(chat));
        else _host.Store.Delete(chat);
    }

    [Theory]
    [InlineData("replaced")]
    [InlineData("appeared")]
    [InlineData("stale")]
    [InlineData("cancel")]
    [InlineData("policy")]
    public async Task FileRecoveryStaleSaveLeavesNoOriginalOrTemporaryFile(string kind)
    {
        var (chat, version) = await KeepOriginal();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        string folder = Path.Combine(_workspace, "archive");
        string target = Path.Combine(folder, "copy.md");
        Directory.CreateDirectory(folder);
        bool reviewed = false;
        var failure = await Record.ExceptionAsync(() => _host.SaveRetainedAsync(chat, version, "archive/copy.md", (_, _) =>
        {
            reviewed = true;
            switch (kind)
            {
                case "replaced":
                    Directory.Move(folder, folder + "-old");
                    Directory.CreateDirectory(folder);
                    break;
                case "appeared": File.WriteAllText(target, "written by another user"); break;
                case "stale": _host.Store.Rename(chat, "moved on"); break;
                case "cancel": cancel.Cancel(); break;
                case "policy": _host.ConfigureTemporary(_host.Settings with { DisabledToolsets = Toolset.Files }); break;
            }
            return Task.FromResult(true);
        }, cancel.Token));
        Assert.True(reviewed);
        Assert.NotNull(failure);
        if (kind == "appeared") Assert.Equal("written by another user", File.ReadAllText(target));
        else Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(_workspace, ".hermes-tmp-*", SearchOption.AllDirectories));
        Assert.Contains("UPDATED", File.ReadAllText(Path.Combine(_workspace, RecoveryPath)));
        using var reopened = new AgentHost(_profile);
        Assert.Equal(version, Assert.Single(reopened.RetainedVersions(chat)).Id);
    }

    [Fact]
    public async Task FileRecoveryDeletedCurrentFileCanOnlyBeCopiedUnderAnotherName()
    {
        var (chat, version) = await KeepOriginal();
        string source = Path.Combine(_workspace, RecoveryPath);
        File.Delete(source);
        var missing = await _host.CompareRetainedAsync(chat, version, Token);
        Assert.True(missing.AfterAvailable);
        Assert.Null(missing.AfterText);
        Assert.Contains("--- a/", missing.Diff);
        await Assert.ThrowsAsync<IOException>(() => _host.SaveRetainedAsync(chat, version, RecoveryPath, NoRecoveryReview, Token));
        foreach (string forbidden in new[] { "../outside", ".git/config", ".env", ".hermes/plans/new.md", "sub/../e.md" })
            await Assert.ThrowsAsync<ArgumentException>(() => _host.SaveRetainedAsync(chat, version, forbidden, NoRecoveryReview, Token));
        Assert.False(File.Exists(source));
    }

    [Theory]
    [InlineData("oversized")]
    [InlineData("binary")]
    [InlineData("link")]
    public async Task FileRecoverySkipsUnsafeCurrentFilesAndLinkDestinations(string kind)
    {
        if (kind == "link" && OperatingSystem.IsWindows()) return;
        var (chat, version) = await KeepOriginal();
        string source = Path.Combine(_workspace, RecoveryPath);
        File.Delete(source);
        switch (kind)
        {
            case "oversized": File.WriteAllText(source, new string('a', 65_537)); break;
            case "binary": File.WriteAllBytes(source, [0, 3, 5]); break;
            case "link":
                var external = _root.CreateSubdirectory("external").FullName;
                var file = Path.Combine(external, "hidden.md");
                File.WriteAllText(file, "private external data");
                File.CreateSymbolicLink(source, file);
                Directory.CreateSymbolicLink(Path.Combine(_workspace, "linked"), external);
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    _host.SaveRetainedAsync(chat, version, "linked/here.md", NoRecoveryReview, Token));
                Assert.False(File.Exists(Path.Combine(external, "here.md")));
                break;
        }
        var comparison = await _host.CompareRetainedAsync(chat, version, Token);
        Assert.False(comparison.AfterAvailable);
        Assert.Equal(Original, comparison.BeforeText);
        Assert.Null(comparison.AfterText);
        Assert.Null(comparison.Diff);
    }

    [Fact]
    public async Task FileRecoveryForgetRequiresTheOriginalUnchangedSelection()
    {
        var (chat, version) = await KeepOriginal();
        using var peer = new AgentHost(_profile);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.ForgetRetainedAsync(chat, version, async (_, ct) =>
        {
            await Assert.ThrowsAsync<IOException>(() => peer.ForgetRetainedAsync(chat, version, Allow, ct));
            peer.Store.Rename(chat, "changed");
            return true;
        }, Token));
        Assert.Equal(version, Assert.Single(peer.RetainedVersions(chat)).Id);
    }
}
