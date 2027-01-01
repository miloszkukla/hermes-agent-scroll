using System.Text;
using System.Text.Json;

namespace Hermes.Tools.Tests;

public sealed partial class SkillBundleTests
{
    private static void Swap(string path, string kind)
    {
        var time = File.GetLastWriteTimeUtc(path);
        string text = File.ReadAllText(path);
        if (kind == "bytes") File.WriteAllText(path, text.Replace("First", "Later"));
        else if (kind == "bom") File.WriteAllText(path, text, Encoding.UTF8);
        else if (kind == "identity")
        {
            File.Move(path, path + ".retained");
            File.WriteAllText(path, text);
        }
        else
        {
            var parent = Path.GetDirectoryName(path)!;
            Directory.Move(parent, parent + ".retained");
            Directory.CreateDirectory(parent);
            File.Move(Path.Join(parent + ".retained", Path.GetFileName(path)), path);
        }
        File.SetLastWriteTimeUtc(path, time);
    }

    [Theory]
    [InlineData("bytes")]
    [InlineData("bom")]
    [InlineData("identity")]
    [InlineData("parent")]
    public async Task EditDeleteAndInvocationAreBoundToTheReviewedFile(string change)
    {
        var catalog = new SkillBundleCatalog(Home);
        var path = Definition("check.yaml", "skills: [bind-guide]\n# First\n");
        Guide("bind-guide");
        var replace = catalog.ReviewSave("check", ["replacement"], overwrite: true);
        var remove = catalog.ReviewDelete("check");
        var use = catalog.ReviewInvocation("check");
        Swap(path, change);
        var changed = File.ReadAllBytes(path);
        Assert.Throws<IOException>(() => catalog.CheckInvocation(use));
        await Assert.ThrowsAsync<IOException>(() => catalog.ApplyAsync(replace, Token));
        await Assert.ThrowsAsync<IOException>(() => catalog.ApplyAsync(remove, Token));
        Assert.Equal(changed, File.ReadAllBytes(path));
        Assert.False(File.Exists(Ledger));
    }

    [Theory]
    [InlineData("bytes")]
    [InlineData("bom")]
    [InlineData("identity")]
    [InlineData("parent")]
    public void GuideIdentityAndRawContentsAreRecheckedEvenWhenThePromptLooksUnchanged(string change)
    {
        var catalog = new SkillBundleCatalog(Home);
        Definition("check.yml", "skills: [bind-guide]");
        var guide = Guide("bind-guide", "First");
        var review = catalog.ReviewInvocation("check");
        Swap(guide, change);
        Assert.Throws<IOException>(() => catalog.CheckInvocation(review));
        Assert.False(File.Exists(Ledger));
    }

    [Fact]
    public void ResolvedMembersAndDisabledPolicyAreRecheckedBeforeActivation()
    {
        var catalog = new SkillBundleCatalog(Home);
        Definition("check.yaml", "skills: [first-guide, missing-guide]");
        Guide("first-guide");
        var first = catalog.ReviewInvocation("check");
        Guide("missing-guide");
        Assert.Throws<IOException>(() => catalog.CheckInvocation(first));
        var both = catalog.ReviewInvocation("check");
        var disabled = new HashSet<string> { "first-guide" };
        Assert.Throws<IOException>(() => catalog.CheckInvocation(both, disabled));
        var limited = catalog.ReviewInvocation("check", disabled: disabled);
        Assert.Throws<IOException>(() => catalog.CheckInvocation(limited));
        Assert.False(File.Exists(Ledger));
    }

    [Fact]
    public async Task CatalogsCannotAdoptAnotherProfilesReviewOrUsage()
    {
        var local = new SkillBundleCatalog(Home);
        var other = new SkillBundleCatalog(Workspace);
        Definition("check.yml", "skills: [profile-guide]");
        Guide("profile-guide");
        var edit = local.ReviewDelete("check");
        var use = local.ReviewInvocation("check");
        Assert.Throws<InvalidOperationException>(() => other.CheckInvocation(use));
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.ApplyAsync(edit, Token));
        Assert.Equal(use.Prompt, local.CheckInvocation(use));
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.RecordUseAsync(use, Token));
        Assert.Empty(Directory.GetFileSystemEntries(Workspace));
        Assert.NotNull(local.Get("check"));
        Assert.False(File.Exists(Ledger));
    }

    [Fact]
    public async Task CancellationBeforePublicationOrRecordingIsSideEffectFree()
    {
        var catalog = new SkillBundleCatalog(Home);
        var cancelled = new CancellationToken(canceled: true);
        var create = catalog.ReviewSave("daily", ["profile-guide"]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.ApplyAsync(create, cancelled));
        Assert.False(Directory.Exists(Home));
        Guide("profile-guide");
        await catalog.ApplyAsync(create, Token);
        var review = catalog.ReviewInvocation("daily");
        _ = catalog.CheckInvocation(review);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.RecordUseAsync(review, cancelled));
        Assert.False(File.Exists(Ledger));
    }

    [Fact]
    public async Task AnotherWriterCannotTakeTheSlotWhileTheLeaseIsBusy()
    {
        var catalog = new SkillBundleCatalog(Home);
        Directory.CreateDirectory(Home);
        var create = catalog.ReviewSave("check", ["one"]);
        Task pending;
        using (await LibraryLease.AcquireAsync(new FileAccessPolicy(Home), Token))
        {
            pending = catalog.ApplyAsync(create, Token);
            Assert.False(pending.IsCompleted);
            Definition("other.yaml", "name: check\nskills: [two]");
        }
        await Assert.ThrowsAsync<IOException>(() => pending);
        Assert.Equal("two", Assert.Single(Assert.Single(catalog.List()).Skills));
        Assert.False(File.Exists(Path.Join(Bundles, "check.yaml")));
    }

    [Fact]
    public async Task TwoCatalogsCannotBothAcceptAReplacementOfTheSameRevision()
    {
        Definition("check.yaml", "skills: [one]");
        var a = new SkillBundleCatalog(Home);
        var b = new SkillBundleCatalog(Home);
        var first = a.ReviewSave("check", ["first"], overwrite: true);
        var second = b.ReviewSave("check", ["second"], overwrite: true);
        Task<bool>[] jobs;
        using (await LibraryLease.AcquireAsync(new FileAccessPolicy(Home), Token))
        {
            jobs = [Apply(a, first), Apply(b, second)];
            Assert.All(jobs, job => Assert.False(job.IsCompleted));
        }
        bool[] accepted = await Task.WhenAll(jobs);
        Assert.Single(accepted, item => item);
        Assert.Equal(accepted[0] ? "first" : "second", Assert.Single(Assert.Single(a.List()).Skills));
        Assert.Single(Directory.GetFileSystemEntries(Bundles));

        static async Task<bool> Apply(SkillBundleCatalog catalog, SkillBundleEdit edit)
        {
            try { await catalog.ApplyAsync(edit, Token); return true; }
            catch (IOException) { return false; }
        }
    }

    [Fact]
    public async Task RecordingSkipsOnlyTheGuideReplacedWhileWaitingForTheLibraryLease()
    {
        var catalog = new SkillBundleCatalog(Home);
        Definition("check.yaml", "skills: [changed-guide, good-guide]");
        var changed = Guide("changed-guide");
        Guide("good-guide");
        var review = catalog.ReviewInvocation("check");
        _ = catalog.CheckInvocation(review);
        Task pending;
        using (await LibraryLease.AcquireAsync(new FileAccessPolicy(Home), Token))
        {
            pending = catalog.RecordUseAsync(review, Token);
            Assert.False(pending.IsCompleted);
            Swap(changed, "identity");
        }
        await pending;
        var usage = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Ledger));
        Assert.False(usage.TryGetProperty("changed-guide", out _));
        Assert.Equal(1, usage.GetProperty("good-guide").GetProperty("use_count").GetInt32());
    }

    [Fact]
    public async Task PackagedUseCannotOverwriteTheLedgerOfANewProfileOverride()
    {
        var catalog = new SkillBundleCatalog(Home);
        Definition("check.yaml", "skills: [systematic-debugging]");
        var review = catalog.ReviewInvocation("check");
        _ = catalog.CheckInvocation(review);
        Task pending;
        const string ledger = """{"systematic-debugging":{"source":"profile","use_count":22}}""";
        using (await LibraryLease.AcquireAsync(new FileAccessPolicy(Home), Token))
        {
            pending = catalog.RecordUseAsync(review, Token);
            Assert.False(pending.IsCompleted);
            Guide("systematic-debugging", "A profile guide installed after admission.");
            File.WriteAllText(Ledger, ledger);
        }
        await pending;
        Assert.Equal(ledger, File.ReadAllText(Ledger));
    }

    [Fact]
    public async Task ReplacingAProfileAfterAdmissionDoesNotPolluteUsageForTheNewProfile()
    {
        var catalog = new SkillBundleCatalog(Home);
        Definition("check.yaml", "skills: [systematic-debugging]");
        var review = catalog.ReviewInvocation("check");
        _ = catalog.CheckInvocation(review);
        Directory.Move(Home, Home + ".retained");
        Definition("check.yaml", "skills: [systematic-debugging]");
        await catalog.RecordUseAsync(review, Token);
        Assert.False(File.Exists(Ledger));
        Assert.False(Directory.Exists(Path.Join(Home, "leases")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HardLinkedOrSymbolicDefinitionsAndGuidesAreNeverFollowed(bool symbolic)
    {
        if (symbolic && OperatingSystem.IsWindows()) return;
        var catalog = new SkillBundleCatalog(Home);
        var outside = Seed("outside.md", "skills: [private-guide]\n");
        string path = Definition("check.yaml", "skills: [private-guide]");
        string guide = Guide("private-guide");
        var edit = catalog.ReviewDelete("check");
        File.Delete(path);
        if (symbolic) File.CreateSymbolicLink(path, outside);
        else FileAccessIdentityTests.Link(outside, path);
        Assert.Empty(catalog.List());
        await Assert.ThrowsAsync<IOException>(() => catalog.ApplyAsync(edit, Token));
        Assert.Equal("skills: [private-guide]\n", File.ReadAllText(outside));
        File.Delete(path);
        Definition("check.yaml", "skills: [private-guide]");
        var guideCopy = Seed("other.md", File.ReadAllText(guide));
        File.Delete(guide);
        if (symbolic) File.CreateSymbolicLink(guide, guideCopy);
        else FileAccessIdentityTests.Link(guideCopy, guide);
        var error = Assert.Throws<InvalidOperationException>(() => catalog.ReviewInvocation("check"));
        Assert.DoesNotContain(Home, error.Message);
        Assert.DoesNotContain(Workspace, error.Message);
        Assert.False(File.Exists(Ledger));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewlyLinkedParentsCannotRedirectBundlePublication(bool profile)
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Home);
        var catalog = new SkillBundleCatalog(Home);
        var create = catalog.ReviewSave("check", ["guide"]);
        if (profile) Directory.Move(Home, Home + "-before");
        Directory.CreateSymbolicLink(profile ? Home : Bundles, Workspace);
        var changed = await Assert.ThrowsAsync<IOException>(() => catalog.ApplyAsync(create, Token));
        Assert.DoesNotContain(Home, changed.Message);
        Assert.DoesNotContain(Workspace, changed.Message);
        Assert.Empty(Directory.GetFileSystemEntries(Workspace));
        Assert.Empty(catalog.List());
        Assert.Null(catalog.ResolveCommand("check", out var ambiguous));
        Assert.True(ambiguous);
    }

    [Fact]
    public async Task UnixReplacementsPreservePermissionsAndRejectReadOnlyTargets()
    {
        if (OperatingSystem.IsWindows()) return;
        var catalog = new SkillBundleCatalog(Home);
        var path = Definition("check.yaml", "skills: [guide]");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        File.SetUnixFileMode(path, mode);
        await catalog.ApplyAsync(catalog.ReviewSave("check", ["second"], overwrite: true), Token);
        Assert.Equal(mode, File.GetUnixFileMode(path));
        File.SetUnixFileMode(path, UnixFileMode.UserRead);
        Assert.Throws<IOException>(() => catalog.ReviewSave("check", ["third"], overwrite: true));
        Assert.Throws<IOException>(() => catalog.ReviewDelete("check"));
    }
}
