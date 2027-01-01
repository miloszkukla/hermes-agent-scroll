using System.Text;
using System.Text.Json;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private const string RecoveryPath = "sample text.md";
    private const string RecoveryMarker = "not-in-the-provider-context-9380";
    private const string Original = RecoveryMarker + "\r\n2\r\n3\r\n4\r\n5\r\n6\r\n7\r\nORIGINAL\r\n";

    private async Task<(string Chat, string Checkpoint)> RecoveryEdit(Encoding? encoding = null, string? content = null)
    {
        RequestTool("patch", """{"path":"sample text.md","old_string":"ORIGINAL","new_string":"UPDATED"}""");
        File.WriteAllText(Path.Combine(_workspace, RecoveryPath), content ?? Original, encoding ?? new UTF8Encoding(true));
        var chat = _host.CreateChat(workspace: _workspace);
        await _host.SendAsync(chat.Id, "patch the last line", new(Approve: Allow), cancellationToken: Token);
        return (chat.Id, Assert.Single(_host.FileHistory(chat.Id)).CheckpointId);
    }

    private async Task<(string Chat, string Version)> KeepOriginal()
    {
        var (chat, checkpoint) = await RecoveryEdit();
        var version = await _host.RetainVersionAsync(chat, checkpoint, RecoveryPath, Allow, Token);
        Assert.NotNull(version);
        return (chat, version.Id);
    }

    [Theory]
    [InlineData("utf8")]
    [InlineData("utf8-bom")]
    [InlineData("utf16-little")]
    [InlineData("utf16-big")]
    public async Task FileRecoveryRequiresFreshReviewsAndPreservesExactBytesOutsideConversation(string kind)
    {
        Encoding encoding = kind switch
        {
            "utf8-bom" => new UTF8Encoding(true),
            "utf16-little" => Encoding.Unicode,
            "utf16-big" => Encoding.BigEndianUnicode,
            _ => new UTF8Encoding(false)
        };
        byte[] expected = [.. encoding.GetPreamble(), .. encoding.GetBytes(Original)];
        var (chat, checkpoint) = await RecoveryEdit(encoding);
        var originalHistory = _host.Store.Messages(chat);
        Assert.Empty(_host.RetainedVersions(chat));
        Assert.DoesNotContain(originalHistory, x => x.Content.Contains(RecoveryMarker));
        Assert.Null(await _host.RetainVersionAsync(chat, checkpoint, RecoveryPath, (_, _) => Task.FromResult(false), Token));
        Assert.Empty(_host.RetainedVersions(chat));
        var retained = await _host.RetainVersionAsync(chat, checkpoint, RecoveryPath, (review, _) =>
        {
            Assert.Equal("retain_version", review.ToolName);
            Assert.Contains("plaintext", review.Details);
            Assert.Contains(Original, review.Details);
            Assert.Contains(checkpoint, review.Details);
            Assert.Contains(RecoveryPath, review.Details);
            Assert.Contains(_workspace, review.Details);
            Assert.Contains(_profile.Name, review.Details);
            return Task.FromResult(true);
        }, Token);
        Assert.NotNull(retained);
        Assert.Equal(expected.Length, retained.Bytes);
        Assert.Equal(32, retained.Id.Length);
        Assert.Equal(checkpoint, Assert.Single(_host.Checkpoints(chat)).Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.RetainVersionAsync(chat, checkpoint, RecoveryPath, Allow, Token));
        Assert.Throws<InvalidOperationException>(() => _host.DeleteChat(chat));

        using var reopened = new AgentHost(new Profile(_profile.Root), _ => throw new InvalidOperationException("No model calls"));
        Assert.Empty(reopened.Checkpoints(chat));
        Assert.Equal(retained, Assert.Single(reopened.RetainedVersions(chat)));
        string source = Path.Combine(_workspace, RecoveryPath);
        File.WriteAllText(source, "hand edited");
        var compare = await reopened.CompareRetainedAsync(chat, retained.Id, Token);
        Assert.True(compare.AfterAvailable);
        Assert.Equal(Original, compare.BeforeText);
        Assert.Equal("hand edited", compare.AfterText);
        Assert.Contains("+hand edited", compare.Diff);
        Assert.DoesNotContain(RecoveryMarker, compare.ToString());
        Assert.DoesNotContain(RecoveryMarker, JsonSerializer.Serialize(compare));

        const string relative = "safe copies/review.md";
        string destination = Path.Combine(_workspace, relative);
        Assert.True((await reopened.SaveRetainedAsync(chat, retained.Id, relative, (_, _) => Task.FromResult(false), Token)).IsError);
        Assert.False(Directory.Exists(Path.GetDirectoryName(destination)));
        var result = await reopened.SaveRetainedAsync(chat, retained.Id, relative, (review, _) =>
        {
            Assert.Equal("save_retained", review.ToolName);
            Assert.Contains(destination, review.Details);
            Assert.Contains(Original, review.Details);
            Assert.Contains(retained.Id, review.Details);
            return Task.FromResult(true);
        }, Token);
        Assert.False(result.IsError);
        Assert.DoesNotContain(RecoveryMarker, result.Content);
        Assert.Equal(expected, File.ReadAllBytes(destination));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(destination));
        Assert.Equal("hand edited", File.ReadAllText(source));
        Assert.Empty(reopened.FileHistory(chat));
        await Assert.ThrowsAsync<IOException>(() => reopened.SaveRetainedAsync(chat, retained.Id, relative, Allow, Token));
        Assert.True((await reopened.ForgetRetainedAsync(chat, retained.Id, (_, _) => Task.FromResult(false), Token)).IsError);
        Assert.False((await reopened.ForgetRetainedAsync(chat, retained.Id, (review, _) =>
        {
            Assert.Equal("forget_retained", review.ToolName);
            Assert.Contains(retained.Id, review.Details);
            Assert.DoesNotContain(RecoveryMarker, review.Details);
            return Task.FromResult(true);
        }, Token)).IsError);
        Assert.Equal(originalHistory.Select(m => m.Content), _host.Store.Messages(chat).Select(m => m.Content));
        Assert.Empty(_host.Store.Search(RecoveryMarker));
        Assert.Empty(_host.RetainedVersions(chat));
        Assert.Equal(expected, File.ReadAllBytes(destination));
        Assert.Equal(checkpoint, Assert.Single(_host.Checkpoints(chat)).Id);
        _host.DeleteChat(chat);
        Assert.Null(reopened.Store.Get(chat));
    }

    [Fact]
    public async Task FileRecoveryUndoAndArchiveStayIndependentOfRetainedVersions()
    {
        var (chat, version) = await KeepOriginal();
        var checkpoint = Assert.Single(_host.Checkpoints(chat));
        Assert.False((await _host.RestoreAsync(chat, checkpoint.Id, Allow, Token)).IsError);
        Assert.Empty(_host.FileHistory(chat));
        Assert.Equal(Original, (await _host.CompareRetainedAsync(chat, version, Token)).BeforeText);
        _host.ArchiveChat(chat, true);
        Assert.Throws<KeyNotFoundException>(() => _host.RetainedVersions(chat));
        Assert.Throws<InvalidOperationException>(() => _host.DeleteChat(chat));
        _host.ArchiveChat(chat, false);
        Assert.Equal(version, Assert.Single(_host.RetainedVersions(chat)).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileRecoveryRemainsRemovableWhenWorkspaceMissingOrReplaced(bool replaced)
    {
        var (chat, version) = await KeepOriginal();
        Directory.Move(_workspace, _workspace + "-old");
        if (replaced)
        {
            Directory.CreateDirectory(_workspace);
            File.WriteAllText(Path.Combine(_workspace, RecoveryPath), "different project");
        }
        using var reopened = new AgentHost(new Profile(_profile.Root));
        Assert.Equal(version, Assert.Single(reopened.RetainedVersions(chat)).Id);
        Assert.NotNull(await Record.ExceptionAsync(() => reopened.CompareRetainedAsync(chat, version, Token)));
        bool offered = false;
        Assert.NotNull(await Record.ExceptionAsync(() => reopened.SaveRetainedAsync(chat, version, "restore.md",
            (_, _) => Task.FromResult(offered = true), Token)));
        Assert.False(offered);
        Assert.False(File.Exists(Path.Combine(_workspace, "restore.md")));
        Assert.False((await reopened.ForgetRetainedAsync(chat, version, Allow, Token)).IsError);
        Assert.Empty(reopened.RetainedVersions(chat));
    }

    [Fact]
    public async Task FileRecoveryRefusesTheOriginalDatabaseInsideAReplacementProfile()
    {
        var (chat, version) = await KeepOriginal();
        _host.Dispose();
        string original = _profile.Home + "-retired";
        Directory.Move(_profile.Home, original);
        Directory.CreateDirectory(_profile.Home);
        foreach (var file in Directory.GetFiles(original))
            File.Move(file, Path.Combine(_profile.Home, Path.GetFileName(file)));
        using var replacement = new AgentHost(_profile);
        Assert.Throws<InvalidOperationException>(() => replacement.RetainedVersions(chat));
        await Assert.ThrowsAsync<InvalidOperationException>(() => replacement.CompareRetainedAsync(chat, version, Token));
    }

    [Fact]
    public async Task FileRecoveryIsBoundToOneSessionProfileAndPhysicalDatabase()
    {
        var (chat, version) = await KeepOriginal();
        var other = _host.CreateChat(workspace: _workspace).Id;
        Assert.Empty(_host.RetainedVersions(other));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.CompareRetainedAsync(other, version, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.ForgetRetainedAsync(other, version, Allow, Token));
        var shared = _host.Store.Create(workspace: _workspace, apiManaged: true);
        Assert.Throws<KeyNotFoundException>(() => _host.RetainedVersions(shared.Id));
        using (var different = new AgentHost(new Profile(_profile.Root, "second")))
            Assert.Throws<KeyNotFoundException>(() => different.RetainedVersions(chat));

        _host.Dispose();
        File.Move(_profile.SessionsPath, _profile.SessionsPath + ".original");
        File.Copy(_profile.SessionsPath + ".original", _profile.SessionsPath);
        using var replacement = new AgentHost(_profile);
        Assert.Throws<InvalidOperationException>(() => replacement.RetainedVersions(chat));
        await Assert.ThrowsAsync<InvalidOperationException>(() => replacement.CompareRetainedAsync(chat, version, Token));
    }
}
