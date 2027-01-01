using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Hermes.Application.Tests;

public sealed class DispatchPauseTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesPause-");
    private readonly Profile _profile;
    private readonly DispatchPause _pause;
    private string Local => Path.Combine(_profile.Home, "ESTOP");
    private string Global => Path.Combine(_profile.Root, "ESTOP");

    public DispatchPauseTests()
    {
        _profile = new(_root.FullName, "one");
        _pause = new(_profile);
    }

    public void Dispose() => _root.Delete(true);

    [Fact]
    public void ProfileAndRootAreIndependentAndLiveAcrossClients()
    {
        var peer = new DispatchPause(_profile);
        var other = new DispatchPause(new Profile(_root.FullName, "two"));
        Assert.Equal(new(false, false, null, null), _pause.Read());
        Assert.False(_pause.IsPaused);
        _pause.EnsureRunning();
        Assert.False(_pause.Resume());
        Assert.False(_pause.Resume(global: true));

        peer.Engage("local maintenance");
        Assert.True(_pause.IsPaused);
        Assert.True(_pause.Read().ProfilePaused);
        Assert.False(_pause.Read().GlobalPaused);
        Assert.False(other.IsPaused);
        other.Engage("all profiles", global: true);
        var both = _pause.Read();
        Assert.True(both.ProfilePaused && both.GlobalPaused);
        Assert.Equal("local maintenance", both.Reason);
        Assert.Equal("all profiles", other.Read().Reason);

        Assert.True(peer.Resume());
        Assert.False(File.Exists(Local));
        Assert.True(File.Exists(Global));
        Assert.True(_pause.IsPaused);
        Assert.False(_pause.Resume());
        Assert.Equal("all profiles", _pause.Read().Reason);
        Assert.Throws<DispatchPausedException>(_pause.EnsureRunning);
        _pause.Engage();
        Assert.True(other.Resume(global: true));
        Assert.False(other.IsPaused);
        Assert.True(peer.IsPaused);
        Assert.True(peer.Resume());
        _pause.EnsureRunning();
    }

    [Fact]
    public void ReadScopeReportsOnlyTheChosenPauseEvenWhenBothAreEngaged()
    {
        _pause.Engage("root maintenance", global: true);
        var root = _pause.ReadScope(true);
        Assert.False(root.ProfilePaused);
        Assert.True(root.GlobalPaused);
        Assert.Equal("root maintenance", root.Reason);
        Assert.NotNull(root.EngagedAt);
        Assert.Equal(new(false, false, null, null), _pause.ReadScope(false));
        _pause.Engage("profile maintenance");
        var profile = _pause.ReadScope(false);
        Assert.True(profile.ProfilePaused);
        Assert.False(profile.GlobalPaused);
        Assert.Equal("profile maintenance", profile.Reason);
        Assert.Equal(root, _pause.ReadScope(true));
        File.WriteAllText(Local, "");
        Assert.Equal(new(true, false, null, null), _pause.ReadScope(false));
        Assert.Equal("root maintenance", _pause.Read().Reason);
        Assert.True(_pause.Resume(global: true));
        Assert.Equal(new(false, false, null, null), _pause.ReadScope(true));
        Assert.True(_pause.ReadScope(false).IsPaused);
    }

    [Fact]
    public void StoredMetadataIsOptionalUtcPrivateAndIdempotent()
    {
        DateTimeOffset start = DateTimeOffset.UtcNow;
        _pause.Engage("  temporary hold  ");
        var state = _pause.Read();
        Assert.Equal("temporary hold", state.Reason);
        Assert.Contains("temporary hold", state.Notice);
        Assert.InRange(state.EngagedAt!.Value, start, DateTimeOffset.UtcNow);
        Assert.Equal(TimeSpan.Zero, state.EngagedAt.Value.Offset);
        var raw = File.ReadAllBytes(Local);
        var json = JsonElement.Parse(raw);
        Assert.Equal("temporary hold", json.GetProperty("reason").GetString());
        Assert.Equal(state.EngagedAt, json.GetProperty("engaged_at").GetDateTimeOffset());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Local));

        _pause.Engage();
        _pause.Engage("   ");
        Assert.Equal(raw, File.ReadAllBytes(Local));
        _pause.Engage("replacement");
        Assert.True(_pause.IsPaused);
        Assert.Equal("replacement", _pause.Read().Reason);
        Assert.Equal([Local], Directory.GetFiles(_profile.Home));
        Assert.True(_pause.Resume());
        Assert.Empty(Directory.GetFiles(_profile.Home));
    }

    [Fact]
    public void AdmissionErrorsCannotDiscloseLocalReasonsPathsOrSensitiveValues()
    {
        _pause.Engage("operator testing token=synthetic-secret");
        var state = _pause.Read();
        Assert.DoesNotContain("synthetic-secret", File.ReadAllText(Local));
        Assert.DoesNotContain("synthetic-secret", state.Notice);
        Assert.Contains("operator testing", state.Notice);
        Assert.DoesNotContain("operator testing", state.ToString());
        var error = Assert.Throws<DispatchPausedException>(_pause.EnsureRunning);
        Assert.Contains("paused", error.Message);
        Assert.DoesNotContain("operator testing", error.Message);
        Assert.DoesNotContain(_profile.Root, error.Message);
        _pause.Engage("different notice", global: true);
        _pause.Resume();
        Assert.Equal(error.Message, Assert.Throws<DispatchPausedException>(_pause.EnsureRunning).Message);
    }

    [Fact]
    public void ExpandedMasksStayWithinTheStoredUnicodeLimit()
    {
        var maximum = "token=x " + string.Concat(Enumerable.Repeat("🧪", 292));
        _pause.Engage(maximum);
        var state = new DispatchPause(_profile).Read();
        Assert.Equal("token=*** " + string.Concat(Enumerable.Repeat("🧪", 290)), state.Reason);
        Assert.NotNull(state.EngagedAt);
    }

    [Fact]
    public void ReasonsCountUnicodeScalarsAndRejectControlsBeforeAnyWrite()
    {
        var maximum = string.Concat(Enumerable.Repeat("🧪", 300));
        foreach (var reason in new[]
        {
            maximum + "x", new string('a', 301), "line\n", "a\0b", "\t", "\r\n", "a\u007fb", "\u202e",
            "\u2067hidden", "one\u2029two", "bad\ud800", "\udfff"
        })
        {
            Assert.Throws<ArgumentException>(() => _pause.Engage(reason));
            Assert.False(File.Exists(Local));
        }
        _pause.Engage(maximum);
        Assert.Equal(maximum, _pause.Read().Reason);
        Assert.Throws<ArgumentException>(() => _pause.Engage("\u001b[0m"));
        Assert.Equal(maximum, _pause.Read().Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("touch")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"reason\":33,\"engaged_at\":true}")]
    [InlineData("{\"reason\":\"line\\nfeed\"}")]
    [InlineData("{\"reason\":\"one\",\"reason\":\"two\"}")]
    [InlineData("{\"reason\":\"\\uD800\"}")]
    [InlineData("{\"engaged_at\":\"not a date\"}")]
    public void MissingOrMalformedMetadataStillPausesUntilExplicitResume(string body)
    {
        File.WriteAllText(Local, body);
        Assert.Equal(new(true, false, null, null), _pause.Read());
        Assert.Throws<DispatchPausedException>(_pause.EnsureRunning);
        Assert.True(_pause.Resume());
        Assert.False(_pause.IsPaused);
    }

    [Fact]
    public void AHandEditedRootSupportsBomAndProvidesFallbackForMalformedProfileData()
    {
        File.WriteAllText(Global, """{"reason":"maintenance 👋","engaged_at":"2026-04-03T11:22:33+00:00"}""",
            new UTF8Encoding(true));
        File.WriteAllBytes(Local, [0xff, 0x80, 0xff]);
        var state = _pause.Read();
        Assert.Equal(new(true, true, "maintenance 👋", new(2026, 4, 3, 11, 22, 33, TimeSpan.Zero)), state);
        File.Delete(Global);
        Assert.Equal(new(true, false, null, null), _pause.Read());
        File.Delete(Local);
        _pause.EnsureRunning();
    }

    private void AssertUnsafe()
    {
        Assert.True(_pause.IsPaused);
        Assert.Equal(new(true, false, null, null), _pause.Read());
        Assert.Throws<DispatchPausedException>(_pause.EnsureRunning);
        Assert.ThrowsAny<IOException>(() => _pause.Engage("cannot replace"));
        Assert.ThrowsAny<IOException>(() => _pause.Resume());
        Assert.True(_pause.IsPaused);
    }

    [Fact]
    public void OversizeFilesAndDirectoriesHoldWithoutReadingReplacingOrDeletingThem()
    {
        using (var stream = File.Create(Local)) stream.SetLength(128L << 20);
        AssertUnsafe();
        Assert.Equal(128L << 20, new FileInfo(Local).Length);
        File.Delete(Local);
        Directory.CreateDirectory(Local);
        AssertUnsafe();
        Assert.True(Directory.Exists(Local));
    }

    [Fact]
    public void SymbolicAndHardLinksCannotSupplyMetadataOrBeReplaced()
    {
        string target = Path.Join(_root.FullName, "outside");
        const string text = """{"reason":"outside data"}""";
        File.WriteAllText(target, text);
        if (OperatingSystem.IsWindows()) Assert.True(CreateHardLink(Local, target, IntPtr.Zero));
        else Assert.Equal(0, MakeHardLink(target, Local));
        AssertUnsafe();
        File.Delete(Local);
        try { File.CreateSymbolicLink(Local, target); }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return; }
        AssertUnsafe();
        Assert.Equal(text, File.ReadAllText(target));
        File.Delete(target);
        AssertUnsafe();
        Assert.NotNull(new FileInfo(Local).LinkTarget);
    }

    [Fact]
    public async Task NamedPipeIsNeverOpenedAsAnOrdinaryReader()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(0, MakeFifo(Local, 0x180));
        var token = TestContext.Current.CancellationToken;
        await Task.Run(AssertUnsafe, token).WaitAsync(TimeSpan.FromSeconds(5), token);
    }

    [Fact]
    public void LinkedParentDoesNotPermitAReadWriteOrResumeOutsideTheProfile()
    {
        var original = _profile.Home + ".original";
        var target = _profile.Home + ".external";
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "ESTOP"), """{"reason":"outside"}""");
        Directory.Move(_profile.Home, original);
        try { Directory.CreateSymbolicLink(_profile.Home, target); }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return; }
        Assert.True(_pause.IsPaused);
        Assert.Null(_pause.ReadScope(false).Reason);
        Assert.Throws<UnauthorizedAccessException>(() => _pause.Engage("cannot replace"));
        Assert.Throws<UnauthorizedAccessException>(() => _pause.Resume());
        var fresh = new DispatchPause(_profile);
        Assert.True(fresh.IsPaused);
        Assert.Null(fresh.Read().Reason);
        Assert.True(File.Exists(Path.Combine(target, "ESTOP")));
    }

    [Fact]
    public void AnUnsearchableDirectoryBlocksDispatchEvenWithNoSentinel()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.False(_pause.IsPaused);
        var mode = File.GetUnixFileMode(_profile.Home);
        try
        {
            File.SetUnixFileMode(_profile.Home, UnixFileMode.None);
            // Root and some containers can still search mode-000 directories.
            try { File.GetAttributes(Local); }
            catch (FileNotFoundException) { return; }
            catch (UnauthorizedAccessException) { }
            Assert.True(_pause.IsPaused);
            Assert.Equal(new(true, false, null, null), _pause.Read());
            Assert.Throws<DispatchPausedException>(_pause.EnsureRunning);
        }
        finally { File.SetUnixFileMode(_profile.Home, mode); }
        Assert.False(_pause.IsPaused);
    }

    [Fact]
    public void MacSystemTemporaryAliasesUseTheSameStopAsTheirPhysicalDirectory()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var path = Path.Join("/tmp", "HermesPause-" + Guid.NewGuid().ToString("N"));
        try
        {
            var alias = new DispatchPause(new Profile(path, "example"));
            var physical = new DispatchPause(new Profile("/private" + path, "example"));
            Assert.False(alias.IsPaused);
            physical.Engage("profile");
            Assert.Equal("profile", alias.ReadScope(false).Reason);
            Assert.True(alias.Resume());
            alias.Engage("root", global: true);
            Assert.Equal("root", physical.ReadScope(true).Reason);
            Assert.True(physical.Resume(global: true));
            Assert.False(alias.IsPaused);
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    [Fact]
    public void AnUnavailableOrReplacedProfileDirectoryFailsClosed()
    {
        var previous = Path.Combine(_root.FullName, "previous");
        Directory.Move(_profile.Home, previous);
        AssertUnsafe();
        Directory.CreateDirectory(_profile.Home);
        File.WriteAllText(Local, """{"reason":"unrelated directory"}""");
        AssertUnsafe();
        Assert.Equal("unrelated directory", new DispatchPause(_profile).Read().Reason);
        Directory.Delete(_profile.Home, true);
        Directory.Move(previous, _profile.Home);
        _pause.EnsureRunning();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SameLengthAndTimestampReplacementCannotBeSilentlyOverwrittenOrCleared(bool global, bool resume)
    {
        string path = global ? Global : Local;
        const string old = """{"reason":"old"}""";
        const string next = """{"reason":"new"}""";
        File.WriteAllText(path, old);
        var modified = File.GetLastWriteTimeUtc(path);
        string staged = path + ".replacement";
        File.WriteAllText(staged, next);
        File.SetLastWriteTimeUtc(staged, modified);
        var race = new DispatchPause(_profile, () => File.Move(staged, path, overwrite: true));
        if (resume) Assert.ThrowsAny<IOException>(() => race.Resume(global));
        else Assert.ThrowsAny<IOException>(() => race.Engage("overwrite", global));
        Assert.Equal(next, File.ReadAllText(path));
        Assert.True(_pause.IsPaused);
        Assert.Equal("new", _pause.Read().Reason);
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, ".hermes-*"));
    }

    [Fact]
    public void AStopPublishedDuringFirstEngageWinsWithoutLeavingTemporaryFiles()
    {
        var race = new DispatchPause(_profile, () => File.WriteAllText(Local, """{"reason":"operator"}"""));
        Assert.ThrowsAny<IOException>(() => race.Engage("concurrent change"));
        Assert.Equal("operator", _pause.Read().Reason);
        Assert.Equal([Local], Directory.GetFiles(_profile.Home));
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int MakeHardLink(string original, string link);

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakeFifo(string path, uint mode);

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLink(string alias, string original, IntPtr security);
}
