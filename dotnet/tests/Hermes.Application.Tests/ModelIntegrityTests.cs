using System.Security.Cryptography;
using Hermes.LocalModels;
using Hermes.LocalModels.Tests;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private sealed class IntegrityProgress(Action<ModelStageProgress> report) : IProgress<ModelStageProgress>
    {
        public void Report(ModelStageProgress value) => report(value);
    }

    private string IntegrityCopy(byte[]? content = null, string? leaf = null, string? directory = null)
    {
        byte[] source = content ?? GgufFixture.Model();
        var folder = directory ?? StagedFolder;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = Path.Join(folder, leaf ?? ModelFileName(source));
        File.WriteAllBytes(path, source);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return path;
    }

    [Fact]
    public void ModelIntegrityUnixOwnerChecksTheHeldFileAgainstTheExpectedUser()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var path = IntegrityCopy();
        using var handle = File.OpenHandle(path);
        LocalFiles.RequireOwner(handle);
        Assert.False(LocalFiles.OwnedUnix(handle, uint.MaxValue));
    }

    [Fact]
    public async Task ModelIntegrityVerifyReportsTheExactCopyWithoutChangingSettingsOrStartingAChat()
    {
        var stage = await _host.StageModelAsync(SourceGguf(), Allow, Token);
        Assert.NotNull(stage);
        var settings = _host.Settings;
        byte[] source = await File.ReadAllBytesAsync(stage.ModelPath, Token);
        _host.Pause.Engage("synthetic");
        var progress = new List<ModelStageProgress>();
        var result = await _host.VerifyStagedModelAsync(stage.ModelPath, new IntegrityProgress(progress.Add), Token);
        Assert.Equal(stage, result.Copy);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(source)), result.Sha256);
        Assert.Equal(stage.Model, result.ToString());
        Assert.All(progress, item =>
        {
            Assert.Equal("Verifying", item.Phase);
            Assert.Equal(source.Length, item.TotalBytes);
        });
        Assert.Equal(0, progress[0].CompletedBytes);
        Assert.Equal(source.Length, progress[^1].CompletedBytes);
        Assert.Equal(source, await File.ReadAllBytesAsync(stage.ModelPath, Token));
        Assert.Equal(settings, _host.Settings);
        Assert.Empty(_host.Store.List());
        Assert.Empty(_routes);
    }

    [Fact]
    public async Task ModelIntegrityStaticVerificationUsesOneExistingProfileWithoutCreatingDatabases()
    {
        var other = new Profile(_profile.Root, "other");
        var path = IntegrityCopy(directory: Path.Join(other.Home, "models"));
        var result = await AgentHost.VerifyStagedModelAsync(other, path, token: Token);
        Assert.Equal(path, result.Copy.ModelPath);
        Assert.Equal([path], Directory.EnumerateFiles(other.Home, "*", SearchOption.AllDirectories));
        await Assert.ThrowsAsync<ArgumentException>(() => _host.VerifyStagedModelAsync(path, token: Token));
        Assert.False(Directory.Exists(StagedFolder));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelIntegrityRejectsSameSizeChangesEvenWhenTimestampsAreRestored(bool external)
    {
        var path = IntegrityCopy(directory: external ? _workspace : null);
        var original = File.GetLastWriteTimeUtc(path);
        var bytes = await File.ReadAllBytesAsync(path, Token);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(path, bytes, Token);
        File.SetLastWriteTimeUtc(path, original);
        if (!external)
        {
            var ex = await Assert.ThrowsAsync<InvalidDataException>(() => _host.VerifyStagedModelAsync(path, token: Token));
            Assert.Contains("SHA-256", ex.Message);
            Assert.DoesNotContain(_profile.Home, ex.Message);
        }
        await IntegrityRefusedBeforeReviewAsync<InvalidDataException>(path);
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("nested")]
    [InlineData("leading-zero")]
    [InlineData("size")]
    [InlineData("uppercase")]
    [InlineData("hex")]
    [InlineData("adapter")]
    public async Task ModelIntegrityManualManagedPathsMustMatchExactNameSizeAndRole(string invalid)
    {
        var bytes = invalid == "adapter"
            ? GgufFixture.Build([("general.architecture", "llama"), ("general.type", "adapter")])
            : GgufFixture.Model();
        var leaf = ModelFileName(bytes);
        string name = invalid switch
        {
            "ordinary" => "manual.gguf",
            "leading-zero" => leaf.Insert(71, "0"),
            "size" => leaf[..71] + (bytes.Length + 1) + ".gguf",
            "uppercase" => leaf.ToUpperInvariant(),
            "hex" => "model-g" + leaf[7..],
            _ => leaf
        };
        PrivateModels();
        var path = IntegrityCopy(bytes, name, invalid == "nested" ? Path.Join(StagedFolder, "nested") : null);
        await Assert.ThrowsAsync<InvalidDataException>(() => _host.VerifyStagedModelAsync(path, token: Token));
        await IntegrityRefusedBeforeReviewAsync<InvalidDataException>(path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelIntegrityRequiresPrivatePermissionsOnBothManagedObjects(bool directory)
    {
        if (OperatingSystem.IsWindows()) return;
        var path = IntegrityCopy();
        var altered = directory ? StagedFolder : path;
        File.SetUnixFileMode(altered, File.GetUnixFileMode(altered) | UnixFileMode.GroupRead);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _host.VerifyStagedModelAsync(path, token: Token));
        await IntegrityRefusedBeforeReviewAsync<UnauthorizedAccessException>(path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelIntegrityRejectsSymlinkSubstitutionAlongSelectedPath(bool directory)
    {
        if (OperatingSystem.IsWindows()) return;
        var path = IntegrityCopy();
        if (directory)
        {
            Directory.Move(StagedFolder, StagedFolder + "-moved");
            Directory.CreateSymbolicLink(StagedFolder, StagedFolder + "-moved");
        }
        else
        {
            File.Move(path, path + ".real");
            File.CreateSymbolicLink(path, path + ".real");
        }
        await Assert.ThrowsAnyAsync<IOException>(() => _host.VerifyStagedModelAsync(path, token: Token));
        await IntegrityRefusedBeforeReviewAsync<IOException>(path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelIntegrityCancellationAtEitherProgressBoundaryLeavesTheCopyUsable(bool atEnd)
    {
        var path = IntegrityCopy();
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var progress = new IntegrityProgress(value =>
        {
            if ((value.CompletedBytes == value.TotalBytes) == atEnd) source.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.VerifyStagedModelAsync(path, progress, source.Token));
        Assert.Equal(path, (await _host.VerifyStagedModelAsync(path, token: Token)).Copy.ModelPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelIntegrityRechecksParentAndFileIdentityAfterReadingEvenMatchingBytes(bool directory)
    {
        if (OperatingSystem.IsWindows()) return;
        var path = IntegrityCopy();
        var progress = new IntegrityProgress(value =>
        {
            if (value.CompletedBytes != value.TotalBytes) return;
            if (directory) Directory.Move(StagedFolder, StagedFolder + "-moved");
            else File.Move(path, path + ".old");
            Assert.Equal(path, IntegrityCopy());
        });
        await Assert.ThrowsAnyAsync<IOException>(() => _host.VerifyStagedModelAsync(path, progress, Token));
        Assert.Equal(path, (await _host.VerifyStagedModelAsync(path, token: Token)).Copy.ModelPath);
    }

    [Fact]
    public async Task ModelIntegrityApprovedProfileCopyLaunchesWithTheVerifiedAlias()
    {
        if (!LocalServerSupport.IsSupported) return;
        var path = IntegrityCopy();
        var checkedModel = await _host.VerifyStagedModelAsync(path, token: Token);
        await using var local = await _host.StartLocalModelAsync(path, LocalInputs().Engine, (request, _) =>
        {
            Assert.Contains(checkedModel.Sha256, request.Details);
            return Task.FromResult(true);
        }, token: Token);
        Assert.NotNull(local);
        Assert.Equal(checkedModel.Copy.Model, local.Model);
        Assert.True(local.IsRunning);
    }

    [Fact]
    public async Task ModelIntegrityAllowsCanonicalBackupsAndOrdinaryExternalNamesButOnlyVerifiesProfileCopies()
    {
        var bytes = GgufFixture.Model();
        string backup = SourceGguf(ModelFileName(bytes), bytes);
        string ordinary = SourceGguf("model-small-q4.gguf", bytes);
        foreach (var path in new[] { backup, ordinary })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => _host.VerifyStagedModelAsync(path, token: Token));
            if (!LocalServerSupport.IsSupported) continue;
            bool reviewed = false;
            Assert.Null(await _host.StartLocalModelAsync(path, LocalInputs().Engine, (request, _) =>
            {
                reviewed = true;
                Assert.Equal(path == backup, request.Details.Contains(Convert.ToHexStringLower(SHA256.HashData(bytes))));
                return Task.FromResult(false);
            }, token: Token));
            Assert.True(reviewed);
        }
        Assert.False(Directory.Exists(StagedFolder));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelIntegrityChangingAStagedCopyDuringApprovalPreventsExecution(bool directory)
    {
        if (!LocalServerSupport.IsSupported || OperatingSystem.IsWindows()) return;
        var bytes = GgufFixture.Model();
        var path = IntegrityCopy(bytes);
        bool reviewed = false;
        await Assert.ThrowsAnyAsync<IOException>(() => _host.StartLocalModelAsync(path, LocalInputs().Engine, (request, _) =>
        {
            reviewed = true;
            Assert.Contains(Convert.ToHexStringLower(SHA256.HashData(bytes)), request.Details);
            if (directory)
            {
                Directory.Move(StagedFolder, StagedFolder + "-moved");
                Assert.Equal(path, IntegrityCopy(bytes));
            }
            else
            {
                bytes[^1] ^= 1;
                File.WriteAllBytes(path, bytes);
            }
            return Task.FromResult(true);
        }, token: Token));
        Assert.True(reviewed);
        Assert.False(File.Exists(path + ".pid"));
        Assert.Empty(_host.Store.List());
    }

    private async Task IntegrityRefusedBeforeReviewAsync<T>(string path) where T : Exception
    {
        if (!LocalServerSupport.IsSupported) return;
        bool asked = false;
        await Assert.ThrowsAnyAsync<T>(() => _host.StartLocalModelAsync(path, LocalInputs().Engine, (_, _) =>
        {
            asked = true;
            return Task.FromResult(false);
        }, token: Token));
        Assert.False(asked);
        Assert.False(File.Exists(path + ".pid"));
        Assert.Empty(_host.Store.List());
        Assert.Empty(_routes);
    }
}
