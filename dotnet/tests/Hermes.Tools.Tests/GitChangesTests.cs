using System.Diagnostics;
using System.Text;

namespace Hermes.Tools.Tests;

// Git generates only disposable fixtures. The reader under test has no executable dependency.
public sealed partial class GitChangesTests : ToolFixture
{
    private static string Executable => OperatingSystem.IsWindows()
        ? Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe") : "/usr/bin/git";
    public static bool HasGit => File.Exists(Executable);

    private async Task<string> Git(params string[] args)
    {
        var info = new ProcessStartInfo(Executable)
        {
            WorkingDirectory = Workspace, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.Environment.Clear();
        info.Environment["HOME"] = Root;
        info.Environment["PATH"] = Path.GetDirectoryName(Executable);
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = Path.Join(Root, "empty-config");
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["LC_ALL"] = "C";
        if (OperatingSystem.IsWindows())
            info.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var option in new[] { "user.name=Unit Test", "user.email=unit@example.test", "commit.gpgsign=false",
                     "core.autocrlf=false", "core.hooksPath=" + Path.Join(Root, "no-hooks"), "protocol.allow=never" })
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(option);
        }
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        using var git = Process.Start(info)!;
        var output = git.StandardOutput.ReadToEndAsync(Token);
        var errors = git.StandardError.ReadToEndAsync(Token);
        try { await git.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(15), Token); }
        finally { if (!git.HasExited) git.Kill(entireProcessTree: true); }
        Assert.True(git.ExitCode == 0, await errors);
        return (await output).TrimEnd('\r', '\n');
    }

    private Task<string> Init() => Git("init", "--initial-branch=main");
    private Task<GitChangesReport> Read(GitChangeMode mode = GitChangeMode.Working, string[]? paths = null,
        bool statOnly = false, string[]? secrets = null) => GitChanges.ReadAsync(Workspace, mode, paths, statOnly, Home, secrets, Token);

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task IndexAndHeadAreIndependentAndStatReturnsNoText()
    {
        await Init();
        Seed("source file", "original\n");
        await Git("add", "source file");
        var first = await Read(GitChangeMode.Staged);
        Assert.Contains("new file mode", first.Diff);
        Assert.Contains("+original", first.Diff);
        await Git("commit", "-qm", "base");
        Assert.True((await Read()).Empty);
        Assert.True((await Read(GitChangeMode.All)).Empty);
        Seed("source file", "indexed\n");
        await Git("add", "source file");
        Seed("source file", "changed\n");
        Seed("other", "brand new");
        var working = await Read();
        Assert.False(working.Truncated);
        Assert.Contains("-indexed\n+changed", working.Diff);
        Assert.DoesNotContain("original", working.Diff);
        Assert.Contains("+brand new\n\\ No newline", working.Diff);
        Assert.Equal(["other"], working.Untracked);
        var staged = await Read(GitChangeMode.Staged);
        Assert.Contains("-original\n+indexed", staged.Diff);
        Assert.DoesNotContain("brand new", staged.Diff);
        Assert.Empty(staged.Untracked);
        var all = await Read(GitChangeMode.All);
        Assert.Contains("-original\n+changed", all.Diff);
        Assert.Contains("+brand new", all.Diff);
        Assert.DoesNotContain("indexed", all.Diff);
        var stat = await Read(GitChangeMode.All, statOnly: true);
        Assert.Equal(all.Stat, stat.Stat);
        Assert.Empty(stat.Diff);
        Assert.Contains("2 files changed, 2 insertions(+), 1 deletion(-)", stat.Stat);
        Assert.DoesNotContain("brand new", stat.Stat);
        Assert.DoesNotContain("brand new", all.ToString());
    }

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task NestedIgnorePrecedenceMatchesGitIncludingEscapesAndNegation()
    {
        await Init();
        Seed(".git/info/exclude", "internal\nvendor/**\n");
        Seed(".gitignore", "tmp/\n!tmp/attempt\n/*.root\n**/cache/*.dat\nlogs/**/trace?\n*.log\n!public.log\n" +
            "\\#secret\n\\!secret\nfile[1-3].bak\nfile[!a-z].bad\n/hidden\nfolder/*.tmp\n");
        Seed("folder/.gitignore", "!ok.tmp\n!keep.log\nlocal\n/sealed/\n");
        Seed("folder/sub/.gitignore", "!also.log\n");
        await Git("add", ".");
        var hidden = new[] { "internal", "tmp/attempt", "vendor/sub/deep", "foo.root", "cache/file.dat", "deep/cache/file.dat",
            "logs/trace1", "logs/sub/deeper/traceA", "other.log", "#secret", "!secret", "file2.bak", "file1.bad",
            "hidden", "folder/bad.tmp", "folder/sub/local", "folder/sealed/x", "folder/other.log" };
        foreach (var path in hidden)
            Seed(path, "never reveal ignored");
        foreach (var path in new[] { "folder/visible.root", "folder/ok.tmp", "folder/keep.log", "public.log", "file4.bak",
                     "filea.bad", "folder/sub/hidden", "folder/sub/also.log", "logs/trace123" })
            Seed(path, "visible");
        var expected = (await Git("ls-files", "-z", "--others", "--exclude-standard")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var actual = await Read();
        Assert.False(actual.Truncated);
        Assert.Equal(expected.Order(), actual.Untracked.Order());
        Assert.DoesNotContain("never reveal ignored", actual.Diff);
    }

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task LiteralPathFiltersDoNotExpandGlobsFlagsOrParentDirectories()
    {
        await Init();
        Seed("sub/[a]", "literal");
        Seed("sub/a", "other");
        Seed("submarine/a", "outside");
        Seed("--cached", "flag");
        var exact = await Read(paths: ["sub/[a]", "--cached"]);
        Assert.Equal(["--cached", "sub/[a]"], exact.Untracked);
        Assert.DoesNotContain("other", exact.Diff);
        Assert.Equal(["sub/[a]", "sub/a"], (await Read(paths: ["sub/"])).Untracked);
        if (!OperatingSystem.IsWindows())
        {
            Assert.True((await Read(paths: ["sub/*"])).Empty);
            Seed("sub/*", "asterisk");
            Assert.Equal(["sub/*"], (await Read(paths: ["sub/*"])).Untracked);
        }
        foreach (var path in new[] { "../other", "sub/../other", "", ":/magic", ".git/config", ".env", Root })
            await Assert.ThrowsAsync<ArgumentException>(() => Read(paths: [path]));
    }

    [Theory(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepackedDeltaContentPackedRefsAndVersionFourIndex(bool offsetDelta)
    {
        await Init();
        var body = string.Concat(Enumerable.Range(0, 320).Select(n => $"A long common text segment {n}.\n"));
        for (var i = 0; i < 16; ++i)
            Seed($"source/fixture-{i:D2}", body + $"selected {i:D2}\n");
        await Git("add", ".");
        await Git("commit", "-qm", "base");
        await Git("-c", "repack.usedeltabaseoffset=" + (offsetDelta ? "true" : "false"), "repack", "-adf", "--window=32", "--depth=16");
        await Git("pack-refs", "--all");
        await Git("update-index", "--index-version=4");
        var idx = Assert.Single(Directory.GetFiles(Path.Join(Workspace, ".git", "objects", "pack"), "*.idx"));
        var packed = await Git("verify-pack", "-v", idx);
        var deltas = packed.Split('\n').Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(p => p.Length == 7 && p[1] == "blob").Select(p => p[0]).ToHashSet();
        Assert.NotEmpty(deltas);
        var tree = await Git("ls-tree", "-r", "HEAD");
        var target = tree.Split('\n').First(line => deltas.Contains(line.Split(' ', '\t')[2])).Split('\t')[1];
        var offset = packed.Split('\n').Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .First(p => p.Length == 7 && p[1] == "blob")[4];
        using (var stream = File.OpenRead(Path.ChangeExtension(idx, ".pack")))
        {
            stream.Position = long.Parse(offset);
            Assert.Equal(offsetDelta ? 6 : 7, (stream.ReadByte() >> 4) & 7);
        }
        Assert.True((await Read(GitChangeMode.All)).Empty);
        Seed(target, body + "working only\n");
        var working = await Read();
        Assert.False(working.Truncated);
        Assert.Contains("-selected " + target[^2..], working.Diff);
        Assert.Contains("+working only", working.Diff);
        await Git("add", target);
        var staged = await Read(GitChangeMode.Staged, paths: [target]);
        Assert.Equal(working.Diff, staged.Diff);
        Assert.True((await Read()).Empty);
    }

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task DistinctHunksDeletionBinaryAndMissingFinalNewline()
    {
        await Init();
        var lines = Enumerable.Range(1, 25).Select(n => $"line {n}\n").ToArray();
        Seed("many", string.Concat(lines));
        Seed("deleted", "previous\n");
        await Git("add", ".");
        await Git("commit", "-qm", "base");
        lines[2] = "change one\n";
        lines[22] = "change two\n";
        Seed("many", string.Concat(lines));
        File.Delete(Path.Join(Workspace, "deleted"));
        Seed("binary", "x\0private bytes");
        var report = await Read();
        Assert.False(report.Truncated);
        Assert.Contains("@@ -1,6 +1,6 @@", report.Diff);
        Assert.Contains("@@ -20,6 +20,6 @@", report.Diff);
        Assert.Contains("+++ /dev/null", report.Diff);
        Assert.Contains("-previous", report.Diff);
        Assert.Contains("Binary files", report.Diff);
        Assert.DoesNotContain("private bytes", report.Diff);
        Assert.DoesNotContain("line 15", report.Diff);
        Assert.Equal("2\t2\tmany", await Git("diff", "--numstat", "--", "many"));
        Assert.Contains("2 insertions(+), 3 deletions(-)", report.Stat);
    }
}
