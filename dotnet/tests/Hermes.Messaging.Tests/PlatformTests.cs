using System.Buffers.Binary;
using System.IO.Pipes;

namespace Hermes.Messaging.Tests;

public sealed class PlatformTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("HermesPlatforms-");
    private string Database => Path.Combine(_home.FullName, "messaging.db");
    private PlatformControls Controls => new(Database, () => []);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void ParseAndOfflineStatusOnlyUseCanonicalNames()
    {
        Assert.Equal(new(null, null), PlatformControls.Parse(""));
        Assert.Equal(new(null, null), PlatformControls.Parse(" LIST "));
        foreach (var name in PlatformControls.Names)
        {
            Assert.Equal(new(name, true), PlatformControls.Parse("pause " + name.ToUpperInvariant()));
            Assert.Equal(new(name, false), PlatformControls.Parse("Resume " + name));
        }
        foreach (string input in new[] { "https://private.example", "list all", "resume", "pause all",
            "pause slack extra", "pause slack\n", "pause\ttelegram", "restart discord", new string('a', 129) })
        {
            var error = Assert.Throws<ArgumentException>(() => PlatformControls.Parse(input));
            Assert.Equal(PlatformControls.Usage, error.Message);
        }
        var offline = new PlatformControls(Database, () => ["telegram", "secret", "telegram"]).Read(Token);
        Assert.False(offline.Running);
        Assert.Equal("configured", Assert.Single(offline.Platforms).State);
        Assert.DoesNotContain("secret", offline.Summary);
        var unavailable = new PlatformControls(Database, () => throw new IOException("private")).Read(Token);
        Assert.Contains("unavailable", unavailable.Summary);
        Assert.DoesNotContain("private", unavailable.Summary);
        Assert.Empty(_home.EnumerateFiles());
    }

    [Fact]
    public async Task PauseResetsOnlyTheReviewedRetryAndStopsAtTheAdmissionGate()
    {
        using var owner = PlatformRun.Start(Database, ["telegram", "slack", "email"], Token);
        owner.Connected("slack");
        owner.Failed("email");
        var first = Controls.Read(Token);
        Assert.True(first.Running);
        Assert.All(first.Platforms, row =>
        {
            Assert.False(row.CanPause);
            Assert.False(row.CanResume);
            Assert.Throws<InvalidOperationException>(() => Controls.Apply(row, true, Token));
        });

        Assert.Equal(2, owner.Retry("telegram"));
        var reviewed = Controls.Read(Token).Platforms.Single(p => p.Name == "telegram");
        Assert.Equal(1, reviewed.Attempts);
        var wait = owner.AdmitRetryAsync("telegram", Token);
        var paused = Controls.Apply(reviewed, true, Token).Platforms.Single(p => p.Name == "telegram");
        Assert.True(paused.CanResume);
        Assert.Throws<InvalidOperationException>(() => Controls.Apply(reviewed, true, Token));
        await Task.Delay(TimeSpan.FromMilliseconds(2100), Token);
        Assert.False(wait.IsCompleted);
        var resumed = Controls.Apply(paused, false, Token);
        Assert.Equal(0, resumed.Platforms.Single(p => p.Name == "telegram").Attempts);
        await wait.WaitAsync(TimeSpan.FromSeconds(1), Token);
        Assert.Throws<InvalidOperationException>(() => Controls.Apply(paused, false, Token));
        Assert.Equal("connecting", Controls.Read(Token).Platforms.Single(p => p.Name == "telegram").State);
        Assert.Equal(2, owner.Retry("telegram"));
        Assert.Throws<InvalidOperationException>(() => Controls.Apply(reviewed, true, Token));
        Assert.Equal("connected", resumed.Platforms.Single(p => p.Name == "slack").State);
        Assert.Equal("failed", resumed.Platforms.Single(p => p.Name == "email").State);
    }

    [Fact]
    public async Task ConcurrentReviewChangesOnlyOnceAndShutdownReleasesPausedWait()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var owner = PlatformRun.Start(Database, ["signal"], stop.Token);
        owner.Retry("signal");
        var reviewed = Assert.Single(Controls.Read(Token).Platforms);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            try { return Controls.Apply(reviewed, true, Token); }
            catch (InvalidOperationException) { return null; }
        }, Token)));
        var paused = Assert.Single(Assert.Single(results.OfType<PlatformSnapshot>()).Platforms);
        Assert.True(paused.CanResume);
        var waiting = owner.AdmitRetryAsync("signal", CancellationToken.None);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(2), Token));
        Assert.Throws<InvalidOperationException>(() => Controls.Apply(paused, false, Token));
        Assert.ThrowsAny<OperationCanceledException>(() => Controls.Read(stop.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => Controls.Apply(paused, false, stop.Token));
    }

    [Fact]
    public void DifferentProfilesOrOwnersCannotUseAnotherReviewOrCopyASubstituteMarker()
    {
        string other = Path.Combine(_home.FullName, "other.db");
        var controls = new PlatformControls(other, () => []);
        using var otherOwner = PlatformRun.Start(other, ["telegram"], Token);
        otherOwner.Retry("telegram");
        using var owner = PlatformRun.Start(Database, ["telegram"], Token);
        Assert.Throws<InvalidOperationException>(() => PlatformRun.Start(Database, ["matrix"], Token));
        owner.Retry("telegram");
        var reviewed = Assert.Single(Controls.Read(Token).Platforms);
        Assert.Throws<InvalidOperationException>(() => controls.Apply(reviewed, true, Token));
        Assert.True(Assert.Single(controls.Read(Token).Platforms).CanPause);
        var stale = File.ReadAllBytes(Database + ".platforms");
        File.Copy(Database + ".platforms", other + ".platforms", overwrite: true);
        Assert.Contains("unavailable", controls.Read(Token).Summary);
        Assert.Throws<InvalidOperationException>(() => controls.Apply(reviewed, true, Token));
        owner.Dispose();
        Assert.False(Controls.Read(Token).Running);
        using var fresh = PlatformRun.Start(Database, ["telegram"], Token);
        fresh.Retry("telegram");
        Assert.Throws<InvalidOperationException>(() => Controls.Apply(reviewed, true, Token));
        Assert.True(Assert.Single(Controls.Read(Token).Platforms).CanPause);
        File.WriteAllBytes(Database + ".platforms", stale.AsSpan(0, 127).ToArray());
        Assert.Contains("unavailable", Controls.Read(Token).Summary);
        Assert.Throws<InvalidOperationException>(() => Controls.Apply(reviewed, true, Token));
    }

    [Fact]
    public void ARunningHostWithMissingControlMarkerCannotBeMistakenForOfflineConfiguration()
    {
        using var owner = PlatformRun.Start(Database, ["telegram"], Token);
        owner.Retry("telegram");
        var controls = new PlatformControls(Database, () => ["slack"]);
        var reviewed = Assert.Single(controls.Read(Token).Platforms);
        File.Delete(Database + ".platforms");
        var result = controls.Read(Token);
        Assert.Empty(result.Platforms);
        Assert.Contains("unavailable", result.Summary);
        Assert.Throws<InvalidOperationException>(() => controls.Apply(reviewed, true, Token));
    }

    [Fact]
    public void InvalidStatusOrInexactMutationResponseCannotBeDisplayed()
    {
        byte[] frame = new byte[13 * PlatformControls.Names.Length];
        void Reject() => Assert.Throws<IOException>(() => PlatformLink.Decode("", frame, null, false));
        Reject();
        frame[0] = 3;
        Reject();
        BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(5), 1);
        Assert.True(Assert.Single(PlatformLink.Decode("", frame, null, false).Platforms).CanPause);
        frame[0] = 255;
        Reject();
        frame[0] = 2;
        frame[1] = 1;
        Reject();
        frame[0] = 0;
        Reject();
        frame[0] = 4;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), 1_000_001);
        Reject();
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), 1);
        var reviewed = new PlatformStatus("owner", "telegram", "retrying", 1, 1);
        Assert.Throws<IOException>(() => PlatformLink.Decode("owner", frame, reviewed, true));
        frame[5] = 2;
        Assert.True(Assert.Single(PlatformLink.Decode("owner", frame, reviewed, true).Platforms).CanResume);
        Assert.Throws<IOException>(() => PlatformLink.Decode("owner", frame[..^1], null, false));
        Assert.Throws<IOException>(() => PlatformLink.Decode("owner", [.. frame, 0], null, false));
    }

    [Fact]
    public async Task AbandonedExchangeTimesOutAndCancelledMutationIsNeverSentLater()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        using var owner = PlatformRun.Start(Database, ["telegram"], Token);
        owner.Retry("telegram");
        var review = Assert.Single(Controls.Read(Token).Platforms);
        string pipe = (OperatingSystem.IsWindows() ? "" : "/tmp/") + "hermes-platforms-" + review.Owner;
        using var stalled = new NamedPipeClientStream(".", pipe, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await stalled.ConnectAsync(limit.Token);
        await stalled.ReadExactlyAsync(new byte[32], limit.Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(() =>
            PlatformLink.Read(Database, review, true, cancel.Token, forcePipe: true), cancel.Token));
        try { Assert.Equal(0, await stalled.ReadAsync(new byte[1], limit.Token)); }
        catch (IOException) { }
        var state = PlatformLink.Read(Database, null, false, limit.Token, forcePipe: true);
        Assert.True(Assert.Single(state!.Platforms).CanPause);
    }

    [Fact]
    public async Task BrokenAndUnauthenticatedClientsCannotPauseOrStrandTheHost()
    {
        using var owner = PlatformRun.Start(Database, ["matrix"], Token);
        owner.Retry("matrix");
        var review = Assert.Single(Controls.Read(Token).Platforms);
        string pipe = (OperatingSystem.IsWindows() ? "" : "/tmp/") + "hermes-platforms-" + review.Owner;
        foreach (int length in new[] { 1, 74 })
        {
            using var invalid = new NamedPipeClientStream(".", pipe, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await invalid.ConnectAsync(3000, Token);
            await invalid.ReadExactlyAsync(new byte[32], Token);
            var forged = new byte[length];
            forged[0] = 1;
            await invalid.WriteAsync(forged, Token);
        }
        PlatformSnapshot? Read(PlatformStatus? row = null) =>
            PlatformLink.Read(Database, row, pause: true, Token, forcePipe: true);
        var current = Assert.Single(Read()!.Platforms);
        Assert.True(current.CanPause);
        Assert.True(Assert.Single(Read(review)!.Platforms).CanResume);
        Assert.True(Assert.Single(Controls.Read(Token).Platforms).CanResume);
    }

    public void Dispose() => _home.Delete(true);
}
