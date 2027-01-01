namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private static Task<bool> NoSavePrompt(SavePreview preview, CancellationToken token) =>
        throw new Xunit.Sdk.XunitException("A rejected export must not reach approval.");

    [Fact]
    public async Task SaveTranscriptRejectsInvalidOrPrivateDestinationsBeforeApproval()
    {
        string id = SaveChat();
        foreach (string target in new[] { "wrong.html", "name", "bad\u202E.md", "sub/../unsafe.md", "//share/name.md" })
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                _host.SaveAsync(id, new("md", target), NoSavePrompt, Token));
        foreach (string path in new[] { "AGENTS.md", "skill.md", ".env.md", "SOUL.md", ".git/config.md", ".ssh/key.md" })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                _host.SaveAsync(id, new("md", Path.Combine(_workspace, path)), NoSavePrompt, Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            _host.SaveAsync(id, new("md", Path.Combine(_profile.Home, "personal.md")), NoSavePrompt, Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            _host.SaveAsync(id, new("json", Path.Combine(_profile.Root, "profiles", "other", "other.json")), NoSavePrompt, Token));
        await Assert.ThrowsAnyAsync<IOException>(() =>
            _host.SaveAsync(id, new("html", Path.Combine(_workspace, "absent", "file.html")), NoSavePrompt, Token));
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            _host.SaveAsync(id, new("js", Path.Combine(_workspace, "code.js")), NoSavePrompt, Token));
        Assert.Empty(Directory.GetFileSystemEntries(_workspace));
    }

    [Fact]
    public async Task SaveTranscriptRejectsSharedEmptyAndUnknownChatsBeforeApproval()
    {
        string api = _host.Store.Create(apiManaged: true).Id;
        _host.Store.Append(api, new("user", "shared"));
        foreach (string id in new[] { api, Guid.NewGuid().ToString("N") })
            await Assert.ThrowsAsync<KeyNotFoundException>(() => _host.SaveAsync(id, new("md"), NoSavePrompt, Token));
        string empty = _host.CreateChat().Id;
        _host.Store.SaveDraft(empty, "uncommitted");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.SaveAsync(empty, new("md"), NoSavePrompt, Token));
        Assert.False(Directory.Exists(Path.Combine(_profile.Home, "sessions", "saved")));
    }

    [Fact]
    public async Task SaveTranscriptRefusesExistingTargetsAndConcurrentCreators()
    {
        string id = SaveChat();
        string target = Path.Combine(_workspace, "existing.md");
        File.WriteAllText(target, "operator");
        await Assert.ThrowsAnyAsync<IOException>(() => _host.SaveAsync(id, new("md", target), NoSavePrompt, Token));
        Assert.Equal("operator", File.ReadAllText(target));
        string other = Path.Combine(_workspace, "appearing.md");
        await Assert.ThrowsAnyAsync<IOException>(() => _host.SaveAsync(id, new("md", other), (p, _) =>
        {
            File.WriteAllText(p.Path, "competitor");
            return Task.FromResult(true);
        }, Token));
        Assert.Equal("competitor", File.ReadAllText(other));
        Assert.Equal(2, Directory.GetFiles(_workspace).Length);
    }

    [Fact]
    public async Task SaveTranscriptDoesNotFollowReplacedOrLinkedFolders()
    {
        if (OperatingSystem.IsWindows()) return;
        string id = SaveChat();
        string before = Path.Combine(_workspace, "original");
        string moved = Path.Combine(_workspace, "moved");
        string link = Path.Combine(_workspace, "link");
        Directory.CreateDirectory(before);
        Directory.CreateSymbolicLink(link, before);
        await Assert.ThrowsAnyAsync<IOException>(() =>
            _host.SaveAsync(id, new("md", Path.Combine(link, "unsafe.md")), NoSavePrompt, Token));
        await Assert.ThrowsAnyAsync<IOException>(() =>
            _host.SaveAsync(id, new("md", Path.Combine(before, "new.md")), (_, _) =>
            {
                Directory.Move(before, moved);
                Directory.CreateDirectory(before);
                return Task.FromResult(true);
            }, Token));
        Assert.Empty(Directory.GetFileSystemEntries(before));
        Assert.Empty(Directory.GetFileSystemEntries(moved));
    }

    [Fact]
    public async Task SaveTranscriptRejectsALinkForTheDefaultDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        string id = SaveChat();
        string container = Path.Combine(_profile.Home, "sessions");
        Directory.CreateDirectory(container);
        Directory.CreateSymbolicLink(Path.Combine(container, "saved"), _workspace);
        await Assert.ThrowsAnyAsync<IOException>(() => _host.SaveAsync(id, new("md"), NoSavePrompt, Token));
        Assert.Empty(Directory.GetFiles(_workspace));
    }

    [Theory]
    [InlineData("append")]
    [InlineData("delete")]
    [InlineData("credentials")]
    public async Task SaveTranscriptRechecksTheReviewedSessionAndCredentials(string change)
    {
        string id = SaveChat();
        string target = Path.Combine(_workspace, "answer.md");
        var expected = change == "delete" ? typeof(KeyNotFoundException) : typeof(InvalidOperationException);
        await Assert.ThrowsAsync(expected, () => _host.SaveAsync(id, new("md", target), (_, _) =>
        {
            if (change == "credentials") _host.ConfigureTemporary(_host.Settings, "changed-key");
            else if (change == "append") _host.Store.Append(id, new("user", "another question"));
            else _host.Store.Delete(id);
            return Task.FromResult(true);
        }, Token));
        Assert.Empty(Directory.GetFiles(_workspace));
    }

    [Fact]
    public async Task SaveTranscriptAllowsUnrelatedAdvancesAndKeepsTheReviewedBytes()
    {
        string id = SaveChat();
        string other = SaveChat("other");
        string? text = null;
        var path = await _host.SaveAsync(id, new("md"), (p, _) =>
        {
            text = p.Content;
            _host.Store.SaveDraft(id, "not part of the preview");
            _host.Store.Append(other, new("user", "different chat"));
            return Task.FromResult(true);
        }, Token);
        Assert.NotNull(path);
        Assert.Equal(text, File.ReadAllText(path));
    }

    [Fact]
    public async Task SaveTranscriptLateApprovalCannotReviveACancelledExport()
    {
        string id = SaveChat();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> pending = _host.SaveAsync(id, new("md"), (_, _) => answer.Task, cancel.Token);
        Assert.False(pending.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), Token));
        answer.SetResult(true);
        Assert.True(pending.IsCanceled);
        Assert.False(Directory.Exists(Path.Combine(_profile.Home, "sessions", "saved")));
    }

    [Fact]
    public async Task SaveTranscriptCancellationAndFailedReviewLeaveNoOutput()
    {
        string id = SaveChat();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _host.SaveAsync(id, new("md"), NoSavePrompt, new(true)));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _host.SaveAsync(id, new("md"), (_, _) =>
            {
                cancel.Cancel();
                return Task.FromResult(true);
            }, cancel.Token));
        await Assert.ThrowsAsync<IOException>(() =>
            _host.SaveAsync(id, new("md"), (_, _) => throw new IOException("approval unavailable"), Token));
        Assert.False(Directory.Exists(Path.Combine(_profile.Home, "sessions", "saved")));
    }
}
