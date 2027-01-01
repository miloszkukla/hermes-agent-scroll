using System.Diagnostics;
using System.IO.Pipes;

namespace Hermes.Messaging.Tests;

public sealed class PlatformProcessTests
{
    private const string PeerVariable = "HERMES_SYNTHETIC_PLATFORM_OWNER";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivateOwnerAcrossRuntimeDirectoriesRejectsStaleReviewsAfterExit(bool crash)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        var home = Directory.CreateTempSubdirectory("HermesPlatforms-");
        string database = Path.Combine(home.FullName, "messaging.db");
        string runtime = Directory.CreateDirectory(Path.Combine(home.FullName, "peer-runtime")).FullName;
        var child = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { typeof(PlatformProcessTests).Assembly.Location, "-method",
                typeof(PlatformProcessTests).FullName + "." + nameof(PeerProcess) }
        };
        child.Environment[PeerVariable] = home.FullName;
        foreach (var key in new[] { "TMPDIR", "TMP", "TEMP", "HOME", "XDG_RUNTIME_DIR" })
            child.Environment[key] = runtime;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var peer = Process.Start(child)!;
        string? socket = null;
        try
        {
            while (!File.Exists(Path.Combine(home.FullName, "ready")))
            {
                if (peer.HasExited) Assert.Fail(await peer.StandardOutput.ReadToEndAsync(limit.Token));
                await Task.Delay(20, limit.Token);
            }
            var control = new PlatformControls(database, () => []);
            var snapshot = control.Read(limit.Token);
            Assert.True(snapshot.Running, snapshot.Summary);
            var original = snapshot.Platforms.Single(p => p.Name == "telegram");
            if (!OperatingSystem.IsWindows()) socket = "/tmp/hermes-platforms-" + original.Owner;
            Assert.True(original.CanPause);
            var paused = control.Apply(original, true, limit.Token).Platforms.Single(p => p.Name == "telegram");
            Assert.True(paused.CanResume);
            Assert.Throws<InvalidOperationException>(() => control.Apply(original, true, limit.Token));
            var changed = control.Apply(paused, false, limit.Token);
            Assert.Equal(0, changed.Platforms.Single(p => p.Name == "telegram").Attempts);
            Assert.Equal("connected", changed.Platforms.Single(p => p.Name == "email").State);
            var reviewed = control.Read(limit.Token).Platforms.Single(p => p.Name == "telegram");
            Assert.True(reviewed.CanPause);
            if (crash) peer.Kill(entireProcessTree: true);
            else await File.WriteAllBytesAsync(Path.Combine(home.FullName, "exit"), [], limit.Token);
            await peer.WaitForExitAsync(limit.Token);
            if (!crash) Assert.Equal(0, peer.ExitCode);
            Assert.False(control.Read(limit.Token).Running);
            Assert.Throws<InvalidOperationException>(() => control.Apply(reviewed, true, limit.Token));

            using var replacement = PlatformRun.Start(database, ["telegram"], Token);
            replacement.Retry("telegram");
            Assert.Throws<InvalidOperationException>(() => control.Apply(original, true, limit.Token));
            Assert.True(Assert.Single(control.Read(limit.Token).Platforms).CanPause);
        }
        finally
        {
            if (!peer.HasExited) peer.Kill(entireProcessTree: true);
            await peer.WaitForExitAsync(Token);
            // Hard exits bypass the named pipe's unlink. Only remove this synthetic owner's socket.
            if (socket != null) File.Delete(socket);
            home.Delete(true);
        }
    }

    [Fact]
    public async Task PeerProcess()
    {
        if (Environment.GetEnvironmentVariable(PeerVariable) is not { } root) return;
        Assert.StartsWith("HermesPlatforms-", new DirectoryInfo(root).Name);
        Assert.Equal(Path.Combine(root, "peer-runtime"), new DirectoryInfo(Path.GetTempPath()).FullName.TrimEnd(Path.DirectorySeparatorChar));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var owner = PlatformRun.Start(Path.Combine(root, "messaging.db"), ["telegram", "email"], Token);
        owner.Retry("telegram");
        owner.Connected("email");
        await File.WriteAllBytesAsync(Path.Combine(root, "ready"), [], limit.Token);
        while (!File.Exists(Path.Combine(root, "exit"))) await Task.Delay(20, limit.Token);
    }

    [Fact]
    public async Task AReplacementPipeCannotReportThatAChangeSucceeded()
    {
        var home = Directory.CreateTempSubdirectory("HermesPlatforms-");
        string database = Path.Combine(home.FullName, "messaging.db");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var controls = new PlatformControls(database, () => []);
            using var run = PlatformRun.Start(database, ["telegram"], Token);
            run.Retry("telegram");
            var reviewed = Assert.Single(controls.Read(limit.Token).Platforms);
            byte[] marker = await File.ReadAllBytesAsync(database + ".platforms", limit.Token);
            run.Dispose();
            string pipe = (OperatingSystem.IsWindows() ? "" : "/tmp/") + "hermes-platforms-" + reviewed.Owner;
            if (!OperatingSystem.IsWindows())
                while (File.Exists(pipe)) await Task.Delay(10, limit.Token);
            using var forged = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance);
            using var claim = File.Open(database + ".platforms.lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            await File.WriteAllBytesAsync(database + ".platforms", marker, limit.Token);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(database + ".platforms", UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var attempt = Task.Run(() => controls.Apply(reviewed, true, limit.Token), limit.Token);
            await forged.WaitForConnectionAsync(limit.Token);
            await forged.WriteAsync(new byte[32], limit.Token);
            await forged.ReadExactlyAsync(new byte[74], limit.Token);
            var imitation = new byte[8 * 13 + 64];
            imitation[0] = 4;
            imitation[1] = 1;
            imitation[5] = 3;
            await forged.WriteAsync(imitation, limit.Token);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => attempt);
            Assert.Equal(PlatformControls.Changed, error.Message);
        }
        finally { home.Delete(true); }
    }
}
