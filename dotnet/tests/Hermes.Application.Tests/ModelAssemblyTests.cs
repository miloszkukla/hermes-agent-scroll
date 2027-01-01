using System.Globalization;
using System.Security.Cryptography;
using Hermes.Core;
using Hermes.LocalModels.Tests;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private sealed class ObserveAssembly(Action<ModelStageProgress> action) : IProgress<ModelStageProgress>
    {
        public void Report(ModelStageProgress value) => action(value);
    }

    private string[] AssemblyParts(bool metadataOnlyFirst = false, string stem = "weights")
    {
        byte[][] data = GgufFixture.Split(metadataOnlyFirst);
        return data.Select((part, i) =>
            SourceGguf(FormattableString.Invariant($"{stem}-{i + 1:D5}-of-{data.Length:D5}.gguf"), part)).ToArray();
    }

    private static string AssemblyHash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ModelAssemblyReviewsExactSourceAndOutputDigestsAndPublishesOnePrivateModel(bool metadataOnlyFirst)
    {
        string[] paths = AssemblyParts(metadataOnlyFirst, "Tiny model");
        byte[][] parts = GgufFixture.Split(metadataOnlyFirst);
        byte[] expected = GgufFixture.Combined();
        var target = Path.Join(StagedFolder, ModelFileName(expected));
        var settings = _host.Settings;
        var seen = new List<ModelStageProgress>();
        int reviews = 0;
        var copy = await _host.MergeModelAsync(paths[0], (request, _) =>
        {
            reviews++;
            Assert.Equal("merge_model", request.ToolName);
            Assert.Contains("Assemble", request.Description);
            Assert.Equal(["Hashing sources", "Planning output"], seen.Select(item => item.Phase).Distinct());
            Assert.False(Directory.Exists(StagedFolder));
            Assert.DoesNotContain("Synthetic split", request.Details);
            Assert.DoesNotContain('\r', request.Details);
            int position = 0;
            for (int i = 0; i < paths.Length; i++)
            {
                string part = string.Create(CultureInfo.InvariantCulture,
                    $"Part {i + 1} of {paths.Length}   {paths[i]}\nSize   {parts[i].Length:N0} bytes\nSHA-256   {AssemblyHash(parts[i])}\n\n");
                Assert.StartsWith(part, request.Details[position..]);
                position += part.Length;
            }
            Assert.StartsWith("Destination   " + target, request.Details[position..]);
            Assert.Contains("SHA-256   " + AssemblyHash(expected), request.Details[position..]);
            Assert.Contains("Free disk space", request.Details);
            Assert.Contains("Estimated RAM", request.Details);
            Assert.Contains("CPU estimate", request.Details);
            Assert.DoesNotContain("LikelyFits", request.Details);
            Assert.DoesNotContain("TooLarge", request.Details);
            Assert.DoesNotContain("UnsupportedContext", request.Details);
            Assert.Contains("separate review", request.Details);
            return Task.FromResult(true);
        }, new ObserveAssembly(item =>
        {
            Assert.False(File.Exists(target));
            seen.Add(item);
        }), Token);
        Assert.NotNull(copy);
        Assert.Equal(1, reviews);
        Assert.Equal(target, copy.ModelPath);
        Assert.Equal(expected.Length, copy.FileBytes);
        Assert.Equal(expected, await File.ReadAllBytesAsync(target, Token));
        Assert.Equal([target], Directory.GetFiles(StagedFolder));
        Assert.Equal(["Hashing sources", "Planning output", "Rechecking sources", "Assembling model", "Verifying model"],
            seen.Select(item => item.Phase).Distinct());
        foreach (var group in seen.GroupBy(item => item.Phase))
        {
            long length = group.Key.EndsWith("sources", StringComparison.Ordinal) ? parts.Sum(p => p.Length) : expected.Length;
            Assert.Equal(0, group.First().CompletedBytes);
            Assert.Equal(length, group.Last().CompletedBytes);
            Assert.All(group, change => Assert.Equal(length, change.TotalBytes));
            Assert.Equal(group.Select(e => e.CompletedBytes).Distinct().Order(), group.Select(e => e.CompletedBytes));
        }
        for (int i = 0; i < paths.Length; i++) Assert.Equal(parts[i], await File.ReadAllBytesAsync(paths[i], Token));
        var listed = Assert.Single(await _host.ListStagedModelsAsync(Token));
        Assert.Equal(copy.Model, listed.Model);
        Assert.Equal(target, listed.ModelPath);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(target));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(StagedFolder));
        }
        Assert.Equal(settings, _host.Settings);
        Assert.Empty(_host.Store.List());
        Assert.Empty(_routes);
    }

    [Fact]
    public async Task ModelAssemblyDeclineDoesNotCreateEvenAnEmptyOutputFolder()
    {
        var paths = AssemblyParts();
        var asked = false;
        Assert.Null(await _host.MergeModelAsync(paths[0], (_, _) =>
        {
            asked = true;
            return Task.FromResult(false);
        }, token: Token));
        Assert.True(asked);
        Assert.False(Directory.Exists(StagedFolder));
        Assert.Empty(await _host.ListStagedModelsAsync(Token));
        Assert.Equal(2, paths.Count(File.Exists));
    }

    [Theory]
    [InlineData("weights.gguf")]
    [InlineData("-00001-of-00002.gguf")]
    [InlineData("weights-1-of-2.gguf")]
    [InlineData("weights-00002-of-00002.gguf")]
    [InlineData("weights-00001-of-00001.gguf")]
    [InlineData("weights-00001-of-00033.gguf")]
    [InlineData("weights-00001-of-00002.GGUF")]
    [InlineData("weights-00001-of-00002.gguf.tmp")]
    [InlineData("weights-00001-of-+0002.gguf")]
    [InlineData("mmproj-fixture-00001-of-00002.gguf")]
    [InlineData("mtp-fixture-00001-of-00002.gguf")]
    [InlineData("token=synthetic-secret-00001-of-00002.gguf")]
    [InlineData("hidden\u202e-00001-of-00002.gguf")]
    [InlineData("./weights-00001-of-00002.gguf")]
    public async Task ModelAssemblyRejectsNoncanonicalOrSensitivePathsBeforeFileAccess(string leaf)
    {
        bool asked = false;
        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            _host.MergeModelAsync(Path.Join(_workspace, leaf), (_, _) =>
            {
                asked = true;
                return Task.FromResult(true);
            }, token: Token));
        Assert.DoesNotContain("synthetic-secret", error.Message);
        Assert.False(asked);
        Assert.False(Directory.Exists(StagedFolder));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("fifo")]
    [InlineData("link")]
    [InlineData("unrelated")]
    [InlineData("wrong-sequence")]
    [InlineData("wrong-count")]
    public async Task ModelAssemblyRejectsMissingInconsistentAndNonRegularSiblingFiles(string reason)
    {
        if (OperatingSystem.IsWindows() && reason is "fifo" or "link") return;
        var paths = AssemblyParts();
        string last = paths[^1];
        File.Delete(last);
        switch (reason)
        {
            case "fifo": Assert.Equal(0, MakeStagePipe(last, 0x180)); break;
            case "link": File.CreateSymbolicLink(last, SourceGguf("target.gguf", GgufFixture.Split()[1])); break;
            case "unrelated": File.WriteAllBytes(last, GgufFixture.Model()); break;
            case "wrong-sequence": File.Copy(paths[0], last); break;
            case "wrong-count": File.WriteAllBytes(last, GgufFixture.Split(true)[1]); break;
        }
        bool asked = false;
        var failure = await Record.ExceptionAsync(() => _host.MergeModelAsync(paths[0], (_, _) =>
        {
            asked = true;
            return Task.FromResult(true);
        }, token: Token).WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.True(failure is IOException or InvalidDataException, failure?.ToString());
        Assert.False(asked);
        Assert.False(Directory.Exists(StagedFolder));
    }

    [Fact]
    public async Task ModelAssemblyRefusesNetworkPrefixesAndLinkedSourceAncestors()
    {
        bool asked = false;
        Task<bool> Review(ApprovalRequest request, CancellationToken token)
        {
            asked = true;
            return Task.FromResult(true);
        }
        foreach (string path in new[] { @"\\unavailable.invalid\private\weights-00001-of-00002.gguf",
            "//unavailable.invalid/private/weights-00001-of-00002.gguf" })
            await Assert.ThrowsAsync<ArgumentException>(() => _host.MergeModelAsync(path, Review, token: Token));
        if (!OperatingSystem.IsWindows())
        {
            var parts = AssemblyParts();
            string other = _workspace + "-linked";
            Directory.CreateSymbolicLink(other, _workspace);
            string linked = Path.Join(other, Path.GetFileName(parts[0]));
            await Assert.ThrowsAnyAsync<IOException>(() => _host.MergeModelAsync(linked, Review, token: Token));
        }
        Assert.False(asked);
        Assert.False(Directory.Exists(StagedFolder));
    }

    [Fact]
    public async Task ModelAssemblyAndSingleFileImportsShareAnExclusiveReservation()
    {
        var parts = AssemblyParts();
        var single = SourceGguf();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = _host.MergeModelAsync(parts[0], (_, _) =>
        {
            asked.TrySetResult();
            return response.Task;
        }, token: cancel.Token);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.StageModelAsync(single, Allow, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.MergeModelAsync(parts[0], Allow, token: Token));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), Token));
        response.SetResult(true);
        Assert.False(Directory.Exists(StagedFolder));
        Assert.NotNull(await _host.StageModelAsync(single, Allow, Token));
    }

    [Fact]
    public async Task ModelAssemblyCannotOverwriteAnIdenticalStandaloneImport()
    {
        var paths = AssemblyParts();
        var original = await _host.StageModelAsync(SourceGguf(body: GgufFixture.Combined()), Allow, Token);
        Assert.NotNull(original);
        var stamp = File.GetLastWriteTimeUtc(original.ModelPath);
        bool asked = false;
        await Assert.ThrowsAsync<IOException>(() => _host.MergeModelAsync(paths[0], (_, _) =>
        {
            asked = true;
            return Task.FromResult(true);
        }, token: Token));
        Assert.False(asked);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(original.ModelPath));
        Assert.Equal(GgufFixture.Combined(), await File.ReadAllBytesAsync(original.ModelPath, Token));
        Assert.Single(await _host.ListStagedModelsAsync(Token));
    }
}
