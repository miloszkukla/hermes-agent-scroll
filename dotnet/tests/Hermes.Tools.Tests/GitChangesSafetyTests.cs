using System.Runtime.InteropServices;

namespace Hermes.Tools.Tests;

[CollectionDefinition("Isolated Git environment", DisableParallelization = true)]
public sealed class GitEnvironmentCollection;

[Collection("Isolated Git environment")]
public sealed partial class GitChangesTests
{
    [Fact]
    public async Task RejectsMissingRootsExplicitCancellationAndInvalidModes()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Read((GitChangeMode)7));
        await Assert.ThrowsAsync<ArgumentException>(() => Read(paths: Enumerable.Repeat("x", 65).ToArray()));
        await Assert.ThrowsAsync<ArgumentException>(() => GitChanges.ReadAsync("//remote/share", token: Token));
        await Assert.ThrowsAsync<ArgumentException>(() => GitChanges.ReadAsync("relative", token: Token));
        using var source = new CancellationTokenSource();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GitChanges.ReadAsync(Workspace, token: source.Token));
        Seed(".git", "gitdir: ../outside\n");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read());
    }

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task IgnoresInheritedOverridesHooksAndConfiguredHelpers()
    {
        await Init();
        Seed("source", "original\n");
        await Git("add", "source");
        await Git("commit", "-qm", "base");
        var marker = Path.Join(Root, "should-never-run");
        var command = OperatingSystem.IsWindows() ? "echo marker > ../should-never-run" : "touch ../should-never-run";
        // Never launch Git again after installing this configuration.
        File.AppendAllText(Path.Join(Workspace, ".git", "config"),
            $"[diff]\n external = {command}\n[diff \"fixture\"]\n textconv = {command}\n[core]\n fsmonitor = {command}\n" +
            $"[filter \"fixture\"]\n clean = {command}\n smudge = {command}\n process = {command}\n");
        Seed(".gitattributes", "source diff=fixture filter=fixture\n");
        Seed("source", "replacement\n");
        var variables = new[] { "GIT_WORK_TREE", "GIT_DIR", "GIT_INDEX_FILE", "GIT_EXTERNAL_DIFF", "GIT_CONFIG_GLOBAL",
            "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_ASKPASS", "GIT_PAGER", "GIT_SSH" };
        var original = variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in variables)
                Environment.SetEnvironmentVariable(name, marker);
            var report = await Read(GitChangeMode.All, paths: ["source"]);
            Assert.Contains("-original\n+replacement", report.Diff);
            Assert.True(report.Truncated);
            Assert.False(File.Exists(marker));
        }
        finally
        {
            foreach (var (name, old) in original)
                Environment.SetEnvironmentVariable(name, old);
        }
    }

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task ExcludesProtectedPathsAndProfileInEveryRevision()
    {
        await Init();
        var blocked = new[] { ".env.local", "profiles/live/SOUL.md", "profiles/other/child", ".ssh/private", "session.db", "key.pem" };
        foreach (var path in blocked)
            Seed(path, "sensitive working text");
        await Git("add", ".");
        await Git("commit", "-qm", "base");
        foreach (var path in blocked)
            File.Delete(Path.Join(Workspace, path));
        await Git("add", "-u");
        Seed(".env", "sensitive untracked");
        Seed("characters", "safe addition\n");
        var home = Path.Join(Workspace, "profiles", "live");
        foreach (var mode in Enum.GetValues<GitChangeMode>())
        {
            var report = await GitChanges.ReadAsync(Workspace, mode, profileHome: home, token: Token);
            Assert.True(report.Truncated);
            Assert.False(report.Empty);
            Assert.DoesNotContain("sensitive", report.Diff);
            Assert.DoesNotContain(".env", report.Stat);
            Assert.DoesNotContain("profiles/", report.Stat);
            if (mode != GitChangeMode.Staged)
                Assert.Equal(["characters"], report.Untracked);
        }
    }

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task RedactionPrecedesHunksAndTerminalControlRemoval()
    {
        await Init();
        const string known = "fixture-secret-value";
        Seed("sample", "-----BEGIN PRIVATE KEY-----\nline1\nline2\nline3\nold concealed\n-----END PRIVATE KEY-----\nold visible\n" + known);
        await Git("add", "sample");
        Seed("sample", "-----BEGIN PRIVATE KEY-----\nline1\nline2\nline3\nnew concealed\n-----END PRIVATE KEY-----\nnew visible\n" + known);
        Seed("new", "token=abc123hidden\nAuthorization: Bearer sk-0123456789abcdef\n" + known + "\u001b[33m\u2068");
        Seed("file-" + known, "unique private content");
        var report = await Read(secrets: [known]);
        Assert.Contains("new visible", report.Diff);
        Assert.Contains("old visible", report.Diff);
        Assert.DoesNotContain("concealed", report.Diff);
        Assert.DoesNotContain("abc123hidden", report.Diff);
        Assert.DoesNotContain("sk-012345", report.Diff);
        Assert.DoesNotContain(known, report.Diff + report.Stat);
        Assert.DoesNotContain("unique private content", report.Diff);
        Assert.DoesNotContain('\u001b', report.Diff);
        Assert.DoesNotContain('\u2068', report.Diff);
    }

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task NoUntrackedDataIfExcludesAreExternalOrUnreadable()
    {
        await Init();
        Seed("tracked", "before\n");
        await Git("add", "tracked");
        Seed("tracked", "after\n");
        Seed("untracked", "hidden by external rules");
        Seed(".gitignore", "[[:digit:]]\n");
        var first = await Read();
        Assert.True(first.Truncated);
        Assert.Empty(first.Untracked);
        Assert.DoesNotContain("hidden by external", first.Diff);
        File.Delete(Path.Join(Workspace, ".gitignore"));
        File.AppendAllText(Path.Join(Workspace, ".git", "config"), "[core]\n excludesFile = ../private\n");
        var second = await Read();
        Assert.Empty(second.Untracked);
        Assert.True(second.Truncated);
        Assert.Contains("-before\n+after", second.Diff);
    }

    [Theory(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    [InlineData(".git/objects/info/alternates")]
    [InlineData(".git/objects/info/http-alternates")]
    [InlineData(".git/commondir")]
    public async Task RefusesExternalStoresWithoutReadingLocations(string file)
    {
        await Init();
        Seed(file, "../escape-marker");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Read());
        Assert.DoesNotContain("escape-marker", error.ToString());
    }

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task SkipsLinkedFilesNestedRepositoriesAndSpecialNodes()
    {
        await Init();
        var outside = Path.Join(Root, "outside");
        File.WriteAllText(outside, "unrelated");
        FileAccessIdentityTests.Link(outside, Path.Join(Workspace, "hardlink"));
        Seed("nested/.git", "gitdir: ../outside");
        Seed("nested/content", "unrelated");
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Join(Workspace, "file"), outside);
            Directory.CreateSymbolicLink(Path.Join(Workspace, "dir"), Root);
            Assert.Equal(0, MakePipe(Path.Join(Workspace, "pipe"), 0x180));
            await Assert.ThrowsAsync<ArgumentException>(() => Read(paths: ["dir/outside"]));
        }
        var report = await Read().WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.False(report.Empty);
        Assert.True(report.Truncated);
        Assert.Empty(report.Diff);
        Assert.Empty(report.Untracked);
        Assert.DoesNotContain("outside", report.Stat);
    }

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakePipe(string path, int mode);

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task RejectsCorruptIndexAndRedirectedMetadata()
    {
        await Init();
        Seed("sample", "first");
        await Git("add", "sample");
        var path = Path.Join(Workspace, ".git", "index");
        var bytes = File.ReadAllBytes(path);
        bytes[16] ^= 1;
        File.WriteAllBytes(path, bytes);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read());
        if (OperatingSystem.IsWindows())
            return;
        var moved = Path.Join(Root, "private-index");
        File.Move(path, moved);
        File.CreateSymbolicLink(path, moved);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Read());
        Assert.DoesNotContain(moved, ex.ToString());
    }

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task BoundsFileSizesCountsAndOutputAndAllowsNarrowSelection()
    {
        await Init();
        Seed("a-large", new string('z', GitSource.BlobLimit + 1));
        Seed("b-long", new string('y', 135_000));
        for (var n = 0; n < 60; ++n)
            Seed($"entry{n:D2}", $"line {n}\n");
        var report = await Read();
        Assert.True(report.Truncated);
        Assert.False(report.Empty);
        Assert.Equal(50, report.Untracked.Count);
        Assert.DoesNotContain("zzzz", report.Diff);
        Assert.Contains("[Diff truncated]", report.Diff);
        Assert.True(report.Diff.Length < 129_000);
        var last = await Read(paths: ["entry59"]);
        Assert.False(last.Truncated);
        Assert.Contains("+line 59", last.Diff);
    }
}
