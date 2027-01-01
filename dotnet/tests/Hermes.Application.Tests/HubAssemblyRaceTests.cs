using Hermes.Core;
using Hermes.LocalModels;
using Hermes.LocalModels.Tests;

namespace Hermes.Application.Tests;

public sealed partial class HubAssemblyTests
{
    private void MakeLibrary()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Library);
        else Directory.CreateDirectory(Library, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public async Task ForeignOrClosedDestinationCannotReceiveAFirstRequest()
    {
        if (!ModelStore.HubSplitSupported) return;
        var parts = GgufFixture.Split();
        var transport = new Transfer(parts);
        var other = Directory.CreateDirectory(Path.Join(_home, "another")).FullName;
        using var foreign = new ModelFolder(other);
        await Assert.ThrowsAsync<IOException>(() =>
            Store().PublishHubSplitAsync(foreign, Build(parts), transport, Allow, null, Token));
        var closed = new ModelFolder(_home);
        closed.Dispose();
        await Assert.ThrowsAsync<IOException>(() =>
            Store().PublishHubSplitAsync(closed, Build(parts), transport, Allow, null, Token));
        Assert.Empty(transport.Members);
        EmptyProfile();
    }

    [Theory]
    [InlineData("before")]
    [InlineData("transfer")]
    [InlineData("review")]
    [InlineData("write")]
    [InlineData("verify")]
    public async Task AReplacedDirectoryCannotReceiveTheModelOrLoseItsOwnFiles(string when)
    {
        if (!OperatingSystem.IsLinux() || !ModelStore.HubSplitSupported) return;
        MakeLibrary();
        var parts = GgufFixture.Split();
        var transport = new Transfer(parts);
        using var folder = new ModelFolder(_home);
        string previous = Path.Join(_home, "previous");
        string bystander = Path.Join(Library, "another-owner.part");
        void Replace()
        {
            Directory.Move(Library, previous);
            MakeLibrary();
            File.WriteAllBytes(bystander, [42]);
        }
        if (when == "before") Replace();
        if (when == "transfer") transport.Halfway = _ => Replace();
        var observer = new Reporter(value =>
        {
            if (value.CompletedBytes != 0 && (when == "write" && value.Phase == "Assembling model" ||
                when == "verify" && value.Phase == "Verifying model")) Replace();
        });
        await Assert.ThrowsAsync<IOException>(() => Store().PublishHubSplitAsync(folder, Build(parts), transport, (_, _) =>
        {
            if (when == "review") Replace();
            return Task.FromResult(true);
        }, observer, Token));
        if (when == "before") Assert.Empty(transport.Members);
        if (when == "transfer") Assert.Single(transport.Members);
        Assert.Empty(Directory.GetFileSystemEntries(previous));
        Assert.Equal(bystander, Assert.Single(Directory.GetFileSystemEntries(Library)));
        Assert.Equal(new byte[] { 42 }, await File.ReadAllBytesAsync(bystander, Token));
    }

    [Fact]
    public async Task ASecondPublisherCanWinWithoutBeingOverwrittenOrCleanedUp()
    {
        if (!ModelStore.HubSplitSupported) return;
        MakeLibrary();
        var parts = GgufFixture.Split();
        var build = Build(parts);
        using var folder = new ModelFolder(_home);
        StagedModel? winner = null;
        async Task<bool> CompetingInstall(ApprovalRequest request, CancellationToken token)
        {
            Assert.Equal("local_merge", request.ToolName);
            using var competing = new ModelFolder(_home);
            winner = await Store().PublishHubSplitAsync(competing, build, new Transfer(parts), Allow, null, token);
            return true;
        }

        await Assert.ThrowsAsync<IOException>(() =>
            Store().PublishHubSplitAsync(folder, build, new Transfer(parts), CompetingInstall, null, Token));
        Assert.NotNull(winner);
        Assert.Equal(winner.ModelPath, Assert.Single(Directory.GetFileSystemEntries(Library)));
        Assert.Equal(GgufFixture.Combined(), await File.ReadAllBytesAsync(winner.ModelPath, Token));
        Assert.Equal(winner.ModelPath, Assert.Single(Store().List(Token)).ModelPath);
    }

    [Fact]
    public async Task ChangedRedactionRulesInvalidateTheFinalReview()
    {
        if (!ModelStore.HubSplitSupported) return;
        bool secret = false;
        var parts = GgufFixture.Split();
        var store = new ModelStore(_home, value => secret ? value.Replace("Hermes/synthetic", "[redacted]") : value,
            () => { }, _ => 1L << 35);
        using var folder = new ModelFolder(_home);
        await Assert.ThrowsAsync<ArgumentException>(() => store.PublishHubSplitAsync(folder, Build(parts), new Transfer(parts), (_, _) =>
        {
            secret = true;
            return Task.FromResult(true);
        }, null, Token));
        Assert.Empty(Directory.GetFileSystemEntries(_home));
    }

    [Fact]
    public async Task SameLengthArtifactDamageFailsTheFinalIndependentDigest()
    {
        if (!OperatingSystem.IsLinux() || !ModelStore.HubSplitSupported) return;
        var parts = GgufFixture.Split();
        // Change a byte beyond the verifier's first 128 KiB read.
        parts[0] = GgufFixture.Build([("general.architecture", "llama"), ("split.no", (ushort)0),
            ("split.count", (ushort)2), ("split.tensors.count", 2)], [new("token_embd.weight", 0, [65536])],
            dataBytes: 262144);
        using var folder = new ModelFolder(_home);
        var changed = false;
        var observer = new Reporter(p =>
        {
            if (p.Phase != "Verifying model" || p.CompletedBytes != 0) return;
            string temporary = Assert.Single(Directory.EnumerateFiles(Library, "*.part"));
            var bytes = File.ReadAllBytes(temporary);
            bytes[^1] ^= 0x40;
            File.WriteAllBytes(temporary, bytes);
            changed = true;
        });
        var error = await Assert.ThrowsAsync<IOException>(() =>
            Store().PublishHubSplitAsync(folder, Build(parts), new Transfer(parts), Allow, observer, Token));
        Assert.True(changed);
        Assert.Contains("integrity check", error.Message);
        EmptyProfile();
    }

    [Fact]
    public async Task UnsafeSelectionsStopBeforeTheTransport()
    {
        if (!ModelStore.HubSplitSupported) return;
        var data = GgufFixture.Split();
        var transport = new Transfer(data);
        using var folder = new ModelFolder(_home);
        var safe = Build(data);
        HubBuild With(HubMember first) => new(safe.Repository, safe.Commit, safe.Label, [first, safe.Members[1]], "");
        var bad = new[]
        {
            With(safe.Members[0] with { Path = "../remote-00001-of-00002.gguf" }),
            With(safe.Members[0] with { Bytes = 0 }),
            With(safe.Members[0] with { Sha256 = new string('Y', 64) }),
            new HubBuild(safe.Repository, "main", "", safe.Members, ""),
            new HubBuild(safe.Repository, safe.Commit, "", safe.Members.Reverse(), ""),
            new HubBuild(safe.Repository, safe.Commit, "", [safe.Members[0]], "")
        };
        foreach (var build in bad)
            await Assert.ThrowsAsync<ArgumentException>(() =>
                Store().PublishHubSplitAsync(folder, build, transport, Allow, null, Token));
        Assert.Empty(transport.Members);
        EmptyProfile();
    }
}
