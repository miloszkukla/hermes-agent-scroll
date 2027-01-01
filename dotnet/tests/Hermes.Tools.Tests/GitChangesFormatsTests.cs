namespace Hermes.Tools.Tests;

public sealed partial class GitChangesTests
{
    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task Sha256IndexDetachedHeadAndRepackedBlobs()
    {
        await Git("init", "--initial-branch=main", "--object-format=sha256");
        Seed("snow 雪", "base ☃\n");
        await Git("add", ".");
        await Git("commit", "-qm", "base");
        await Git("checkout", "--detach", "-q");
        Assert.Equal(64, (await Git("rev-parse", "HEAD")).Length);
        await Git("repack", "-ad");
        Seed("snow 雪", "replacement ☃\n");
        var report = await Read(GitChangeMode.All, paths: ["./snow 雪"]);
        Assert.False(report.Truncated);
        Assert.Contains("-base ☃\n+replacement ☃", report.Diff);
        await Git("add", ".");
        Assert.Equal(report.Diff, (await Read(GitChangeMode.Staged)).Diff);
    }

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task ModeChangesAreIndependentOfFileContents()
    {
        await Init();
        Seed("script", "unchanged\n");
        await Git("add", "script");
        await Git("commit", "-qm", "base");
        await Git("update-index", "--chmod=+x", "script");
        var staged = await Read(GitChangeMode.Staged);
        Assert.Contains("old mode 100644\nnew mode 100755", staged.Diff);
        Assert.DoesNotContain("unchanged", staged.Diff);
        Assert.False(staged.Empty);
        Assert.False(staged.Truncated);
    }

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task RequiredIndexExtensionsAreRejected()
    {
        await Init();
        Seed("file", "untouched\n");
        await Git("add", ".");
        await Git("update-index", "--split-index");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Read());
        Assert.Contains("split index", error.Message);
    }

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task ProtectedNamesAreNeverRenderedEvenWhenFileContentLooksOrdinary()
    {
        await Init();
        foreach (var name in new[] { "passwords.txt", "secrets.yaml", ".secrets", "credentials.toml", "private.p8", "data.tfstate" })
            Seed(name, "ordinary text");
        Seed("invisible\u2028filename", "ordinary text");
        var report = await Read();
        Assert.True(report.Truncated);
        Assert.Empty(report.Diff);
        Assert.Empty(report.Untracked);
    }

    [Fact]
    public void RecheckDetectsAnIgnoreListAddedAfterAnUntrackedScanStarted()
    {
        var scope = new FileAccessPolicy(Workspace);
        var source = new GitSource(scope, Token);
        new GitIgnore(ignoreCase: false).Add(source, scope, "", ".gitignore");
        Seed(".gitignore", "excluded\n");
        Assert.Throws<InvalidDataException>(() => source.Recheck());
    }

    [Fact]
    public void RecheckDetectsAnIgnoreListReplacedSinceItWasParsed()
    {
        var scope = new FileAccessPolicy(Workspace);
        var source = new GitSource(scope, Token);
        var path = Seed(".gitignore", "one\n");
        new GitIgnore(ignoreCase: false).Add(source, scope, "", ".gitignore");
        File.Move(path, path + ".old");
        Seed(".gitignore", "two\n");
        Assert.Throws<InvalidDataException>(() => source.Recheck());
    }
}
