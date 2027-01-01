namespace Hermes.Application.Tests;

public sealed partial class McpPolicyFileTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReplacingAReviewedFileWithIdenticalBytesInvalidatesTheReview(bool settings)
    {
        File.WriteAllText(Settings, "{}");
        using var file = Review();
        var path = settings ? Settings : Policy;
        var copy = path + ".replacement";
        File.Copy(path, copy);
        File.Move(copy, path, overwrite: true);
        Assert.Throws<IOException>(() => file.Verify());
        Assert.Throws<IOException>(() => file.Save(Updated, () => { }, Token));
        Assert.False(File.Exists(Writer));
        Assert.Equal(Original, File.ReadAllText(Policy));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SameSizeEditsWithRestoredTimestampsAreCheckedByBytes(bool settings)
    {
        File.WriteAllText(Settings, """{"chatTextSize":14}""");
        using var file = Review();
        var path = settings ? Settings : Policy;
        var stamp = File.GetLastWriteTimeUtc(path);
        string revision = settings ? """{"chatTextSize":15}""" : Original.Replace("reader", "writer");
        Assert.Throws<IOException>(() => file.Save(Updated, () =>
        {
            File.WriteAllText(path, revision);
            File.SetLastWriteTimeUtc(path, stamp);
        }, Token));
        Assert.Equal(revision, File.ReadAllText(path));
        Assert.Empty(Stages);
    }

    [Fact]
    public void SettingsAppearingDuringTheFinalCheckCancelTheEdit()
    {
        using var file = Review();
        Assert.Throws<IOException>(() => file.Save(Updated, () => File.WriteAllText(Settings, "{}"), Token));
        Assert.Equal(Original, File.ReadAllText(Policy));
        Assert.Empty(Stages);
    }

    [Fact]
    public void ASecondSettingsWriterCannotPassThroughThePublicationLock()
    {
        using var file = Review();
        var peer = new Profile(_profile.Root, _profile.Name);
        Exception? observed = null;
        file.Save(Updated, () =>
        {
            observed = Record.Exception(() => peer.SaveConnection("mcp.json", "{}", Original));
        }, Token);
        Assert.IsType<IOException>(observed);
        Assert.Equal(Updated, File.ReadAllText(Policy));
        peer.SaveConnection("mcp.json", "{}", Updated);
        Assert.Equal("{}", File.ReadAllText(Policy));
        Assert.Empty(Stages);
    }

    [Fact]
    public void ConventionalWriterCanBlockPublicationAndInvalidateAnotherReview()
    {
        using var file = Review();
        using var second = McpPolicyFile.Open(_profile, Token);
        using (_profile.LockSettings())
            Assert.Throws<IOException>(() => file.Save(Updated, () => { }, Token));
        Assert.Equal(Original, File.ReadAllText(Policy));
        _profile.SaveConnection("mcp.json", "{}", Original);
        Assert.Throws<IOException>(() => second.Save(Updated, () => { }, Token));
        Assert.Equal("{}", File.ReadAllText(Policy));
        Assert.Empty(Stages);
    }

    [Fact]
    public async Task SimultaneousClientsHaveAtMostOneWinner()
    {
        using var first = Review();
        using var second = McpPolicyFile.Open(new Profile(_profile.Root, _profile.Name), Token);
        using var start = new ManualResetEventSlim();
        Task<bool> Send(McpPolicyFile file) => Task.Run(() =>
        {
            start.Wait(Token);
            try
            {
                file.Save(Updated, () => { }, Token);
                return true;
            }
            catch (IOException) { return false; }
        }, Token);
        var a = Send(first);
        var b = Send(second);
        start.Set();
        var results = await Task.WhenAll(a, b);
        Assert.Single(results, x => x);
        Assert.Equal(Updated, File.ReadAllText(Policy));
        Assert.Empty(Stages);
    }

    [Fact]
    public async Task DisposingDuringCheckDefersHandleCleanupAndPreventsPublication()
    {
        using var file = Review();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var saving = Task.Run(() => Record.Exception(() => file.Save(Updated, () =>
        {
            entered.Set();
            release.Wait(Token);
        }, Token)), Token);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5), Token));
            file.Dispose();
            Assert.Throws<ObjectDisposedException>(() => file.Verify());
            Assert.Throws<ObjectDisposedException>(() => file.Save(Updated, () => { }, Token));
        }
        finally { release.Set(); }
        Assert.IsType<IOException>(await saving);
        Assert.Equal(Original, File.ReadAllText(Policy));
        Assert.Empty(Stages);
    }

    [Fact]
    public void ReplacingThePendingTemporaryDoesNotDeleteOrPublishTheNewOwnersFile()
    {
        using var file = Review();
        var error = Assert.Throws<McpPolicyFile.RecoveryNeeded>(() => file.Save(Updated, () =>
            Profile.WriteAtomic(Stages.Single(), "private-fixture"), Token));
        var retained = Assert.Single(Stages);
        Assert.Contains(Path.GetFileName(retained), error.Message);
        Assert.DoesNotContain(_profile.Home, error.Message);
        Assert.DoesNotContain("private-fixture", error.ToString());
        Assert.Equal("private-fixture", File.ReadAllText(retained));
        Assert.Equal(Original, File.ReadAllText(Policy));
    }

    [Fact]
    public void ChangedSettingsAfterExchangeRestoreOnlyOurOwnRevision()
    {
        using var file = Review();
        Assert.Throws<IOException>(() => file.Save(Updated, () => { }, Token,
            () => File.WriteAllText(Settings, "{}")));
        Assert.Equal(Original, File.ReadAllText(Policy));
        Assert.Equal("{}", File.ReadAllText(Settings));
        Assert.Empty(Stages);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IndependentLateChangesKeepTheirContentAndTheDisplacedFileForRecovery(bool replace)
    {
        using var file = Review();
        var error = Assert.Throws<McpPolicyFile.RecoveryNeeded>(() => file.Save(Updated, () => { }, Token, () =>
        {
            if (replace) Profile.WriteAtomic(Policy, "{}");
            else File.WriteAllText(Policy, "{}");
        }));
        Assert.Equal("{}", File.ReadAllText(Policy));
        var backup = Assert.Single(Stages);
        Assert.Equal(Original, File.ReadAllText(backup));
        Assert.Contains(Path.GetFileName(backup), error.Message);
        Assert.DoesNotContain(_profile.Home, error.Message);
        Assert.DoesNotContain("private-fixture", error.ToString());
    }
}
