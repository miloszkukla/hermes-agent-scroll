using Hermes.Core;
using Hermes.LocalModels;
using Hermes.LocalModels.Tests;

namespace Hermes.Application.Tests;

public sealed partial class HubAssemblyTests
{
    [Fact]
    public void SpaceBeforeInspectionIncludesPaddingForRepackingSmallTensors()
    {
        const long source = 32L * 1024 * 1024;
        long padded = source + GgufReader.MaxHeaderBytes + (4096 - 32L) * 131072;
        Assert.True(ModelStore.HubOutputAllowance(source) >= padded);
        Assert.Equal(GgufReader.MaxFileBytes, ModelStore.HubOutputAllowance(GgufReader.MaxFileBytes));
        Assert.True(ModelStore.HubOutputAllowance(1024) < source + GgufReader.MaxHeaderBytes);
    }

    [Fact]
    public void LinuxStorageUsesAnUnlinkedOwnedFileWithoutAnyReopenPermissions()
    {
        if (!OperatingSystem.IsLinux() || !ModelStore.HubSplitSupported) return;
        using var folder = new ModelFolder(_home);
        using var first = folder.OpenHubTemporary();
        using var second = folder.OpenHubTemporary();
        LocalFiles.RequireOwner(first);
        Assert.Equal(0, LocalFiles.InspectAnonymous(first).Length);
        RandomAccess.Write(first, "one"u8, 0);
        RandomAccess.Write(second, "two"u8, 0);
        Assert.Equal(3, LocalFiles.InspectAnonymous(first).Length);
        Assert.NotEqual(LocalFiles.InspectAnonymous(first).FileId, LocalFiles.InspectAnonymous(second).FileId);
        Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(first));
        Assert.Throws<IOException>(() => LocalFiles.Inspect(first));
        Assert.Empty(Directory.GetFileSystemEntries(_home));
        File.SetUnixFileMode(first, UnixFileMode.UserRead);
        Assert.Throws<IOException>(() => LocalFiles.InspectAnonymous(first));
        string sibling = Path.Join(_home, "sibling");
        File.WriteAllBytes(sibling, [1]);
        using var ordinary = File.OpenHandle(sibling);
        File.SetUnixFileMode(ordinary, UnixFileMode.None);
        Assert.Throws<IOException>(() => LocalFiles.InspectAnonymous(ordinary));
        File.SetUnixFileMode(ordinary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public void WindowsStorageIsExclusiveAndDisappearsOnClose()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var folder = new ModelFolder(_home);
        using (var handle = folder.OpenHubTemporary())
        {
            string path = Assert.Single(Directory.GetFileSystemEntries(_home));
            Assert.Equal(".tmp", Path.GetExtension(path));
            RandomAccess.Write(handle, "synthetic"u8, 0);
            LocalFiles.RequireOwner(handle);
            Assert.Equal(9, LocalFiles.Inspect(handle).Length);
            var error = Record.Exception(() =>
            {
                using var another = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            });
            Assert.True(error is IOException or UnauthorizedAccessException);
        }
        Assert.Empty(Directory.GetFileSystemEntries(_home));
    }

    [Fact]
    public async Task UnsupportedPlatformsRefuseBeforeTransport()
    {
        if (ModelStore.HubSplitSupported) return;
        var parts = GgufFixture.Split();
        var transport = new Transfer(parts);
        using var folder = new ModelFolder(_home);
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() =>
            Store().PublishHubSplitAsync(folder, Build(parts), transport, Allow, null, Token));
        Assert.Empty(transport.Members);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("initial")]
    [InlineData("mid-transfer")]
    [InlineData("after-review")]
    [InlineData("verification")]
    public async Task DiskHeadroomCoversRemainingPartsOutputAndReserveThroughoutTheOperation(string phase)
    {
        if (!ModelStore.HubSplitSupported) return;
        var parts = GgufFixture.Split();
        var build = Build(parts);
        var transport = new Transfer(parts);
        using var folder = new ModelFolder(_home);
        long peak = build.Bytes + ModelStore.HubOutputAllowance(build.Bytes) + ModelStore.ReserveBytes;
        long? capacity = phase switch { "unknown" => null, "initial" => peak - 1, _ => peak };
        if (phase == "mid-transfer") transport.Halfway = _ => capacity = peak - build.Members[0].Bytes - 1;
        var store = Store(free: _ => capacity);
        bool reviewed = false;
        var observer = new Reporter(value =>
        {
            if (phase == "verification" && value.Phase == "Verifying model") capacity = ModelStore.ReserveBytes - 1;
        });
        var error = await Assert.ThrowsAsync<IOException>(() => store.PublishHubSplitAsync(folder, build, transport, (_, _) =>
        {
            reviewed = true;
            if (phase == "after-review") capacity = ModelStore.ReserveBytes + GgufFixture.Combined().Length - 1;
            return Task.FromResult(true);
        }, observer, Token));
        Assert.Contains("free space", error.Message);
        Assert.Equal(phase is "after-review" or "verification", reviewed);
        if (phase is "initial" or "unknown") Assert.Empty(transport.Members);
        if (phase == "mid-transfer") Assert.Single(transport.Members);
        EmptyProfile();
    }

    [Theory]
    [InlineData("Downloading parts")]
    [InlineData("Verifying parts")]
    [InlineData("Planning output")]
    [InlineData("Rechecking parts")]
    [InlineData("Assembling model")]
    [InlineData("Verifying model")]
    public async Task CancellationAtEveryBoundaryClosesSourcesAndPublishesNothing(string phase)
    {
        if (!ModelStore.HubSplitSupported) return;
        var parts = GgufFixture.Split(metadataOnlyFirst: true);
        var transport = new Transfer(parts);
        using var folder = new ModelFolder(_home);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var observer = new Reporter(p =>
        {
            if (p.Phase == phase && p.CompletedBytes > 0) cancel.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Store().PublishHubSplitAsync(folder, Build(parts), transport, Allow, observer, cancel.Token));
        Assert.All(transport.Sinks, output => Assert.False(output.CanWrite));
        EmptyProfile();
    }

    [Theory]
    [InlineData("before")]
    [InlineData("transfer")]
    [InlineData("approve")]
    [InlineData("write")]
    [InlineData("verification")]
    public async Task PauseCannotBeBypassedByAnEarlierApproval(string when)
    {
        if (!ModelStore.HubSplitSupported) return;
        var parts = GgufFixture.Split();
        bool paused = when == "before";
        var transport = new Transfer(parts);
        if (when == "transfer") transport.Halfway = _ => paused = true;
        using var folder = new ModelFolder(_home);
        var observer = new Reporter(p =>
        {
            if (p.CompletedBytes > 0 && (when == "write" && p.Phase == "Assembling model" ||
                when == "verification" && p.Phase == "Verifying model")) paused = true;
        });
        var store = Store(() => { if (paused) throw new DispatchPausedException(); });
        await Assert.ThrowsAsync<DispatchPausedException>(() => store.PublishHubSplitAsync(folder, Build(parts), transport,
            (_, _) => { paused = when == "approve"; return Task.FromResult(true); }, observer, Token));
        if (when == "before") Assert.Empty(transport.Members);
        if (when == "transfer") Assert.Single(transport.Members);
        EmptyProfile();
    }

    [Fact]
    public async Task StalledTransferCannotRetainAuthorityOrAnOpenWriterAfterCancellation()
    {
        if (!ModelStore.HubSplitSupported) return;
        var parts = GgufFixture.Split();
        using var folder = new ModelFolder(_home);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var stall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new Transfer(parts) { Halfway = _ => ready.TrySetResult(), Stall = stall };
        var task = Store().PublishHubSplitAsync(folder, Build(parts), transport, Allow, null, cancel.Token);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5), Token));
        var held = Assert.Single(transport.Sinks);
        Assert.Throws<ObjectDisposedException>(() => held.WriteByte(1));
        stall.TrySetResult();
        EmptyProfile();
    }
}
