using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Hermes.Core;
using Hermes.LocalModels;
using Hermes.LocalModels.Tests;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private string StagedFolder => Path.Combine(_profile.Home, "models");

    private string SourceGguf(string leaf = "personal-name.gguf", byte[]? body = null)
    {
        string path = Path.Join(_workspace, leaf);
        File.WriteAllBytes(path, body ?? GgufFixture.Model(name: "synthetic-private-header"));
        return path;
    }

    private void PrivateModels()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(StagedFolder);
        else Directory.CreateDirectory(StagedFolder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static string ModelFileName(byte[] bytes) =>
        $"model-{Convert.ToHexStringLower(SHA256.HashData(bytes))}-{bytes.Length}.gguf";

    [Fact]
    public async Task ModelStageReviewsAnExactPrivateCopyAndListWithoutLaunchingAnything()
    {
        var path = SourceGguf();
        byte[] source = await File.ReadAllBytesAsync(path, Token);
        var original = _host.Settings;
        Assert.Empty(await _host.ListStagedModelsAsync(Token));
        Assert.False(Directory.Exists(StagedFolder));
        int prompts = 0;
        var staged = await _host.StageModelAsync(path, (request, _) =>
        {
            prompts++;
            Assert.Equal("local_stage", request.ToolName);
            Assert.Contains(path, request.Details);
            Assert.Contains(Path.Join(StagedFolder, ModelFileName(source)), request.Details);
            Assert.Contains(Convert.ToHexStringLower(SHA256.HashData(source)), request.Details);
            Assert.Contains("Free disk space", request.Details);
            Assert.Contains("RAM", request.Details);
            Assert.DoesNotContain("synthetic-private-header", request.Details);
            Assert.False(Directory.Exists(StagedFolder));
            return Task.FromResult(true);
        }, Token);
        Assert.NotNull(staged);
        Assert.Equal(1, prompts);
        Assert.Equal(Path.Join(StagedFolder, ModelFileName(source)), staged.ModelPath);
        Assert.Equal(source.Length, staged.FileBytes);
        Assert.StartsWith("gguf-llama-", staged.Model);
        Assert.DoesNotContain(_profile.Home, staged.ToString());
        Assert.Equal(source, await File.ReadAllBytesAsync(path, Token));
        Assert.Equal(source, await File.ReadAllBytesAsync(staged.ModelPath, Token));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(staged.ModelPath));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(StagedFolder));
        }
        File.Delete(path);
        var listed = Assert.Single(await _host.ListStagedModelsAsync(Token));
        Assert.Equal(staged.ModelPath, listed.ModelPath);
        Assert.Equal(staged.Model, listed.Model);
        Assert.Equal(staged.FileBytes, listed.FileBytes);
        using var other = new AgentHost(new Profile(_root.FullName, "other"));
        Assert.Empty(await other.ListStagedModelsAsync(Token));
        Assert.Equal(original, _host.Settings);
        Assert.Empty(_host.Store.List());
        Assert.Empty(_routes);
    }

    [Fact]
    public async Task ModelStageApprovalIsNeverImplicitAndPauseDoesNotBlockReading()
    {
        string path = SourceGguf();
        int prompts = 0;
        Task<bool> No(ApprovalRequest request, CancellationToken token)
        {
            prompts++;
            return Task.FromResult(false);
        }
        Assert.Null(await _host.StageModelAsync(path, No, Token));
        Assert.Equal(1, prompts);
        await Assert.ThrowsAsync<DispatchPausedException>(() => _host.StageModelAsync(path, (_, _) =>
        {
            _host.Pause.Engage("synthetic");
            return Task.FromResult(true);
        }, Token));
        await Assert.ThrowsAsync<DispatchPausedException>(() => _host.StageModelAsync(path, No, Token));
        Assert.Empty(await _host.ListStagedModelsAsync(Token));
        Assert.False(Directory.Exists(StagedFolder));
        Assert.Equal(1, prompts);
        Assert.Empty(_routes);
    }

    [Fact]
    public async Task ModelStagePreventsConcurrentAndLateApprovalAfterCancellation()
    {
        var path = SourceGguf();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = _host.StageModelAsync(path, (_, _) =>
        {
            arrived.TrySetResult();
            return decision.Task;
        }, stop.Token);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.StageModelAsync(path, Allow, Token));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10), Token));
        decision.SetResult(true);
        Assert.False(Directory.Exists(StagedFolder));
        Assert.Empty(await _host.ListStagedModelsAsync(Token));
        Assert.NotNull(await _host.StageModelAsync(path, Allow, Token));
    }

    [Theory]
    [InlineData("mmproj-fixture.gguf")]
    [InlineData("mtp-fixture.gguf")]
    [InlineData("part-00001-of-00002.gguf")]
    [InlineData("broken.gguf")]
    [InlineData("adapter.gguf")]
    public async Task ModelStageRejectsUnsupportedFilesBeforeReview(string name)
    {
        var body = name switch
        {
            "broken.gguf" => "GGUF"u8.ToArray(),
            "adapter.gguf" => GgufFixture.Build([("general.architecture", "llama"), ("general.type", "adapter")]),
            _ => GgufFixture.Model()
        };
        bool asked = false;
        await Assert.ThrowsAsync<InvalidDataException>(() => _host.StageModelAsync(SourceGguf(name, body), (_, _) =>
        {
            asked = true;
            return Task.FromResult(true);
        }, Token));
        Assert.False(asked);
        Assert.False(Directory.Exists(StagedFolder));
    }

    [Theory]
    [InlineData("source")]
    [InlineData("mutate")]
    [InlineData("folder")]
    [InlineData("replacement")]
    [InlineData("target")]
    public async Task ModelStageRefusesReplacementEvenAtTheSamePath(string race)
    {
        string path = SourceGguf();
        byte[] source = await File.ReadAllBytesAsync(path, Token);
        string target = Path.Join(StagedFolder, ModelFileName(source));
        if (race != "folder") PrivateModels();
        bool approved = false;
        await Assert.ThrowsAnyAsync<IOException>(() => _host.StageModelAsync(path, (_, _) =>
        {
            approved = true;
            switch (race)
            {
                case "source":
                    var original = File.GetLastWriteTimeUtc(path);
                    File.Move(path, path + ".old");
                    File.WriteAllBytes(path, source);
                    File.SetLastWriteTimeUtc(path, original);
                    break;
                case "mutate":
                    source[^1]++;
                    File.WriteAllBytes(path, source);
                    break;
                case "replacement":
                    Directory.Move(StagedFolder, StagedFolder + ".old");
                    PrivateModels();
                    break;
                case "folder": PrivateModels(); break;
                case "target": File.WriteAllBytes(target, "operator-owned"u8.ToArray()); break;
            }
            return Task.FromResult(true);
        }, Token));
        Assert.True(approved);
        if (race == "target") Assert.Equal("operator-owned", await File.ReadAllTextAsync(target, Token));
        else Assert.False(File.Exists(target));
        Assert.Empty(await _host.ListStagedModelsAsync(Token));
    }

    [Fact]
    public async Task ModelStageNeverReplacesAnExistingSuccessfulImport()
    {
        var path = SourceGguf();
        var staged = await _host.StageModelAsync(path, Allow, Token);
        Assert.NotNull(staged);
        var before = File.GetLastWriteTimeUtc(staged.ModelPath);
        bool asked = false;
        await Assert.ThrowsAsync<IOException>(() => _host.StageModelAsync(path, (_, _) =>
        {
            asked = true;
            return Task.FromResult(true);
        }, Token));
        Assert.False(asked);
        Assert.Equal(before, File.GetLastWriteTimeUtc(staged.ModelPath));
        Assert.Single(await _host.ListStagedModelsAsync(Token));
    }

    [Fact]
    public async Task ModelStageIgnoresPartialTruncatedAndUnmanagedEntries()
    {
        string source = SourceGguf();
        var staged = await _host.StageModelAsync(source, Allow, Token);
        Assert.NotNull(staged);
        File.Copy(source, Path.Join(StagedFolder, "partial.gguf.part"));
        File.Copy(source, Path.Join(StagedFolder, "unmanaged.gguf"));
        File.WriteAllBytes(staged.ModelPath, "truncated"u8.ToArray());
        Assert.Empty(await _host.ListStagedModelsAsync(Token));
        await File.WriteAllBytesAsync(staged.ModelPath, new byte[(int)staged.FileBytes], Token);
        Assert.Empty(await _host.ListStagedModelsAsync(Token));
    }

    [Fact]
    public async Task ModelStageRejectsFifosAndLinkedPathsWithoutWaitingForAWriter()
    {
        if (OperatingSystem.IsWindows()) return;
        var pipe = Path.Join(_workspace, "pipe.gguf");
        Assert.Equal(0, MakeStagePipe(pipe, 0x180));
        var source = SourceGguf();
        var link = Path.Join(_workspace, "linked.gguf");
        File.CreateSymbolicLink(link, source);
        bool asked = false;
        foreach (var path in new[] { pipe, link })
            await Assert.ThrowsAnyAsync<IOException>(() => _host.StageModelAsync(path, (_, _) =>
            {
                asked = true;
                return Task.FromResult(true);
            }, Token).WaitAsync(TimeSpan.FromSeconds(5), Token));
        Directory.CreateSymbolicLink(StagedFolder, _workspace);
        await Assert.ThrowsAnyAsync<IOException>(() => _host.StageModelAsync(source, (_, _) =>
        {
            asked = true;
            return Task.FromResult(true);
        }, Token));
        await Assert.ThrowsAnyAsync<IOException>(() => _host.ListStagedModelsAsync(Token));
        Assert.False(asked);
        Assert.Empty(Directory.GetFiles(_workspace, "*.part"));
    }

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakeStagePipe(string path, uint mode);
}
