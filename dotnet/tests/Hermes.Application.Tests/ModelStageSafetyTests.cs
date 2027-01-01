using Hermes.LocalModels.Tests;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData("unknown", 0)]
    [InlineData("before", 0)]
    [InlineData("decision", 1)]
    [InlineData("writing", 1)]
    [InlineData("publish", 1)]
    public async Task ModelStageRequiresVerifiedFreeSpaceThroughoutCopy(string shortAt, int expectedReviews)
    {
        var path = SourceGguf();
        long bytes = new FileInfo(path).Length;
        var seen = 0;
        var reviews = 0;
        var store = new ModelStore(_profile.Home, _host.RedactCredentials, _host.Pause.EnsureRunning, _ =>
        {
            seen++;
            return (shortAt, seen) switch
            {
                ("unknown", _) => null,
                ("before", 1) or ("decision", 2) or ("writing", 3) => ModelStore.ReserveBytes + bytes - 1,
                ("publish", 4) => ModelStore.ReserveBytes - 1,
                _ => ModelStore.ReserveBytes + bytes
            };
        });
        var error = await Assert.ThrowsAsync<IOException>(() => store.StageAsync(path, (_, _) =>
        {
            reviews++;
            return Task.FromResult(true);
        }, Token));
        Assert.Contains("free space", error.Message);
        Assert.Equal(expectedReviews, reviews);
        Assert.Empty(store.List(Token));
        if (Directory.Exists(StagedFolder)) Assert.Empty(Directory.GetFileSystemEntries(StagedFolder));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("pause")]
    [InlineData("replace")]
    [InlineData("tamper")]
    [InlineData("race")]
    public async Task ModelStageMidCopyFailureNeverPublishesAnIncompleteFile(string action)
    {
        if (OperatingSystem.IsWindows() && action is "replace" or "tamper") return;
        byte[] source = GgufFixture.Build([("general.architecture", "llama")], dataBytes: 524288);
        string path = SourceGguf(body: source);
        var target = Path.Join(StagedFolder, ModelFileName(source));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var changed = false;
        string? temporary = null;
        var store = new ModelStore(_profile.Home, _host.RedactCredentials, () =>
        {
            _host.Pause.EnsureRunning();
            if (changed || !Directory.Exists(StagedFolder)) return;
            temporary = Directory.EnumerateFiles(StagedFolder, "*.part").SingleOrDefault();
            if (temporary == null || new FileInfo(temporary).Length == 0) return;
            changed = true;
            Assert.False(File.Exists(target));
            Assert.Empty(new ModelStore(_profile.Home, _host.RedactCredentials, _host.Pause.EnsureRunning).List(Token));
            switch (action)
            {
                case "cancel": cancel.Cancel(); break;
                case "pause": _host.Pause.Engage(); break;
                case "replace":
                    File.Move(temporary, temporary + ".outside");
                    File.WriteAllBytes(temporary, "unrelated replacement"u8.ToArray());
                    break;
                case "tamper":
                    using (var stream = new FileStream(temporary, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                    {
                        stream.Position = source.Length - 1;
                        stream.WriteByte(123);
                    }
                    break;
                case "race":
                    File.WriteAllBytes(target, "operator-owned"u8.ToArray());
                    break;
            }
        }, _ => 1L << 30);
        var failure = await Record.ExceptionAsync(() => store.StageAsync(path, Allow, cancel.Token));
        Assert.True(changed);
        Assert.NotNull(failure);
        if (action == "cancel") Assert.IsAssignableFrom<OperationCanceledException>(failure);
        else if (action == "pause") Assert.IsType<DispatchPausedException>(failure);
        else Assert.IsAssignableFrom<IOException>(failure);
        if (action == "race") Assert.Equal("operator-owned", await File.ReadAllTextAsync(target, Token));
        else Assert.False(File.Exists(target));
        if (action == "replace") Assert.Equal("unrelated replacement", await File.ReadAllTextAsync(temporary!, Token));
        else Assert.False(File.Exists(temporary));
        Assert.Empty(store.List(Token));
        Assert.Equal(source, await File.ReadAllBytesAsync(path, Token));
    }

    [Fact]
    public async Task ModelStageRequiresPrivatePermissionsAndNeverListsLinkedOrSpecialFiles()
    {
        if (OperatingSystem.IsWindows()) return;
        var source = SourceGguf();
        var staged = await _host.StageModelAsync(source, Allow, Token);
        Assert.NotNull(staged);
        File.SetUnixFileMode(staged.ModelPath, UnixFileMode.UserRead | UnixFileMode.OtherRead);
        Assert.Empty(await _host.ListStagedModelsAsync(Token));
        File.Delete(staged.ModelPath);
        File.CreateSymbolicLink(staged.ModelPath, source);
        Assert.Empty(await _host.ListStagedModelsAsync(Token));
        File.Delete(staged.ModelPath);
        Assert.Equal(0, MakeStagePipe(staged.ModelPath, 0x180));
        Assert.Empty(await _host.ListStagedModelsAsync(Token).WaitAsync(TimeSpan.FromSeconds(5), Token));
        File.SetUnixFileMode(StagedFolder, UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.UserExecute | UnixFileMode.OtherExecute);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _host.StageModelAsync(source, Allow, Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _host.ListStagedModelsAsync(Token));
    }

    [Fact]
    public async Task ModelStageRefusesAnOversizedDirectoryOrPreCancelledEnumeration()
    {
        PrivateModels();
        for (int i = 0; i < 513; i++) File.WriteAllBytes(Path.Join(StagedFolder, $"scratch-{i}"), []);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.ListStagedModelsAsync(stop.Token));
        await Assert.ThrowsAsync<IOException>(() => _host.ListStagedModelsAsync(Token));
        await Assert.ThrowsAsync<IOException>(() => _host.StageModelAsync(SourceGguf(), Allow, Token));
        Assert.Equal(513, Directory.GetFiles(StagedFolder).Length);
    }

    [Fact]
    public async Task ModelStageNeverPresentsASecretOrAControlBearingPathForReview()
    {
        bool asked = false;
        foreach (var leaf in new[] { "token=synthetic-secret.gguf", "model\u202eg.gguF" })
        {
            var ex = await Assert.ThrowsAsync<ArgumentException>(() => _host.StageModelAsync(SourceGguf(leaf), (_, _) =>
            {
                asked = true;
                return Task.FromResult(true);
            }, Token));
            Assert.DoesNotContain("synthetic-secret", ex.Message);
        }
        Assert.False(asked);
        Assert.False(Directory.Exists(StagedFolder));
    }
}
