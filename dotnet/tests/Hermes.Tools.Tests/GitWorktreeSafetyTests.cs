using System.Runtime.InteropServices;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed partial class GitChangesTests
{
    private string EmptyLinked()
    {
        Directory.CreateDirectory(Linked);
        string admin = Directory.CreateDirectory(Path.Join(CommonGit, "worktrees", "sample")).FullName;
        Directory.CreateDirectory(Path.Join(CommonGit, "objects"));
        Directory.CreateDirectory(Path.Join(CommonGit, "refs"));
        File.WriteAllText(DotGit, "gitdir: " + admin + "\n");
        File.WriteAllText(Path.Join(admin, "commondir"), "../..\n");
        File.WriteAllText(Path.Join(admin, "gitdir"), DotGit + "\n");
        File.WriteAllText(Path.Join(admin, "HEAD"), "ref: refs/heads/linked\n");
        File.WriteAllText(Path.Join(Linked, "pending.md"), "selected worktree\n");
        return admin;
    }

    [Fact]
    public async Task LinkedUnbornBranchDoesNotBorrowThePrimaryIndexOrHead()
    {
        EmptyLinked();
        File.WriteAllText(Path.Join(CommonGit, "HEAD"), "invalid HEAD");
        File.WriteAllText(Path.Join(CommonGit, "index"), "invalid index");
        var report = await LinkedDiff();
        Assert.Equal(["pending.md"], report.Untracked);
        Assert.Contains("selected worktree", report.Diff);
        Assert.True((await LinkedDiff(GitChangeMode.Staged)).Empty);
    }

    [Theory]
    [InlineData("commondir", "")]
    [InlineData("commondir", "../../..")]
    [InlineData("commondir", "../..\nother")]
    [InlineData("commondir", "folder/../../..")]
    [InlineData("gitdir", "../../../../other/.git")]
    [InlineData("gitdir", "../../../../linked checkout/.git/..")]
    [InlineData("gitdir", "//unreviewed.invalid/share/.git")]
    [InlineData("gitdir", "gitdir: ../../../../linked checkout/.git")]
    [InlineData(".git", "gitdir: ../workspace/elsewhere/worktrees/sample")]
    [InlineData(".git", "gitdir: ../workspace/.git/other/sample")]
    [InlineData(".git", "gitdir: ../workspace/.git/worktrees/sample/")]
    [InlineData(".git", "gitdir: ../workspace/alias/../.git/worktrees/sample")]
    [InlineData(".git", "gitdir: ../workspace/.git/worktrees/sample\nsecond line")]
    [InlineData(".git", "gitdir: ../workspace/.git/worktrees/sample\u202e")]
    [InlineData(".git", "gitdir: file:///unreviewed.invalid/sample")]
    [InlineData(".git", "gitdir: //unreviewed.invalid/share/.git/worktrees/sample")]
    [InlineData(".git", "gitdir: \\\\unreviewed.invalid\\share\\.git\\worktrees\\sample")]
    [InlineData(".git", "gitdir: ../workspace/.git/worktrees/other")]
    [InlineData(".git", "gitdir: ../workspace/.git/worktrees/.env")]
    [InlineData(".git", "not a git pointer")]
    public async Task LinkedNoncanonicalOrNonreciprocalRoutesNeverReachApproval(string filename, string text)
    {
        var admin = EmptyLinked();
        File.WriteAllText(filename == ".git" ? DotGit : Path.Join(admin, filename), text + "\n");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => LinkedDiff(approve: UnexpectedGitReview));
        Assert.DoesNotContain("unreviewed.invalid", error.ToString());
    }

    [Theory]
    [InlineData(".git")]
    [InlineData("gitdir")]
    [InlineData("commondir")]
    public async Task LinkedOversizedOrMalformedPointerBytesAreNotDisclosed(string route)
    {
        string admin = EmptyLinked();
        string path = route == ".git" ? DotGit : Path.Join(admin, route);
        foreach (var bytes in new[] { new byte[8193], new byte[] { 0xC0, 0x80 }, new byte[] { 0xEF, 0xBB, 0xBF, 0x61 } })
        {
            File.WriteAllBytes(path, bytes);
            await Assert.ThrowsAsync<InvalidOperationException>(() => LinkedDiff(approve: UnexpectedGitReview));
        }
    }

    [Theory]
    [InlineData(".git", true)]
    [InlineData("gitdir", true)]
    [InlineData("commondir", true)]
    [InlineData(".git", false)]
    [InlineData("gitdir", false)]
    [InlineData("commondir", false)]
    public async Task LinkedRouteBindsBothIdentityAndBytesAcrossTheReview(string route, bool replace)
    {
        string admin = EmptyLinked();
        string path = route == ".git" ? DotGit : Path.Join(admin, route);
        bool asked = false;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => LinkedDiff(approve: (_, _) =>
        {
            asked = true;
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            byte[] bytes = File.ReadAllBytes(path);
            if (replace) File.Move(path, path + ".prior");
            else bytes[0] ^= 1;
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, stamp);
            return Task.FromResult(true);
        }));
        Assert.True(asked);
        Assert.DoesNotContain(Linked, error.ToString());
        Assert.DoesNotContain("selected worktree", error.ToString());
    }

    [Theory]
    [InlineData("linked")]
    [InlineData("common")]
    [InlineData("worktrees")]
    [InlineData("admin")]
    public async Task LinkedFolderSwapWithIdenticalContentsCannotReuseApproval(string which)
    {
        if (OperatingSystem.IsWindows()) return;
        string admin = EmptyLinked();
        string path = which switch
        {
            "linked" => Linked,
            "common" => CommonGit,
            "worktrees" => Path.GetDirectoryName(admin)!,
            _ => admin
        };
        bool moved = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => LinkedDiff(approve: (_, _) =>
        {
            string saved = path + ".old";
            Directory.Move(path, saved);
            Directory.CreateDirectory(path);
            foreach (var item in Directory.GetFileSystemEntries(saved))
            {
                string to = Path.Join(path, Path.GetFileName(item));
                if (Directory.Exists(item)) Directory.Move(item, to);
                else File.Move(item, to);
            }
            moved = true;
            return Task.FromResult(true);
        }));
        Assert.True(moved);
        Assert.Equal(["pending.md"], (await LinkedDiff()).Untracked);
    }

    [Theory]
    [InlineData(".git")]
    [InlineData("gitdir")]
    [InlineData("commondir")]
    [InlineData("common")]
    [InlineData("admin")]
    [InlineData("worktrees")]
    public async Task LinkedSymbolicLinksInTheRoutingChainAreForbidden(string which)
    {
        if (OperatingSystem.IsWindows()) return;
        string admin = EmptyLinked();
        string path = which switch
        {
            ".git" => DotGit,
            "common" => CommonGit,
            "admin" => admin,
            "worktrees" => Path.GetDirectoryName(admin)!,
            _ => Path.Join(admin, which)
        };
        string retained = path + ".real";
        if (Directory.Exists(path))
        {
            Directory.Move(path, retained);
            Directory.CreateSymbolicLink(path, retained);
        }
        else
        {
            File.Move(path, retained);
            File.CreateSymbolicLink(path, retained);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => LinkedDiff(approve: UnexpectedGitReview));
    }

    [Theory]
    [InlineData(".git")]
    [InlineData("gitdir")]
    [InlineData("commondir")]
    public async Task LinkedHardlinksAndFifosDoNotEnterTheRoute(string which)
    {
        if (OperatingSystem.IsWindows()) return;
        string admin = EmptyLinked();
        string path = which == ".git" ? DotGit : Path.Join(admin, which);
        Assert.Equal(0, MakeGitLink(path, Path.Join(Root, "hardlink")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => LinkedDiff(approve: UnexpectedGitReview));
        File.Delete(path);
        Assert.Equal(0, MakePipe(path, 0x180));
        await Assert.ThrowsAsync<InvalidOperationException>(() => LinkedDiff(approve: UnexpectedGitReview));
    }

    [Fact]
    public async Task LinkedProtectedRootsAndSensitiveReviewPathsAreNeverShown()
    {
        var admin = EmptyLinked();
        foreach (string home in new[] { Linked, Workspace, CommonGit, Path.GetDirectoryName(admin)!, admin })
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                GitChanges.ReadAsync(Linked, profileHome: home, token: Token, approve: UnexpectedGitReview));
        foreach (string secret in new[] { "linked checkout", "workspace" })
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                GitChanges.ReadAsync(Linked, knownSecrets: [secret], token: Token, approve: UnexpectedGitReview));
    }

    [Fact]
    public async Task LinkedReviewCannotBeBypassedOrReusedForABrokenRoute()
    {
        var admin = EmptyLinked();
        using var inspection = new GitInspection(Linked, GitChangeMode.Working, [], false, Home, [], Token, true);
        Assert.Throws<InvalidDataException>(() => inspection.Read());
        await inspection.Worktree!.ApproveAsync(Allow, Token);
        File.WriteAllText(Path.Join(admin, "gitdir"), "/wrong/file\n");
        Assert.Throws<InvalidDataException>(() => inspection.Read());
    }

    [Theory]
    [InlineData("objects/info/alternates")]
    [InlineData("objects/info/http-alternates")]
    [InlineData("commondir")]
    [InlineData("reftable")]
    public async Task LinkedAuthorizationDoesNotEnableExternalObjectReaders(string path)
    {
        EmptyLinked();
        Seed(".git/" + path, "another-store");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => LinkedDiff());
        Assert.DoesNotContain("another-store", error.ToString());
    }

    [Theory]
    [InlineData("[core]\nworktree = ../unreviewed")]
    [InlineData("[core]\nbare = true")]
    [InlineData("[extensions]\nobjectFormat = sha256")]
    [InlineData("[extensions]\nworktreeConfig = false")]
    public async Task LinkedLocalSettingsCannotRedirectOrRedefineTheRepository(string settings)
    {
        string admin = EmptyLinked();
        File.WriteAllText(Path.Join(admin, "config.worktree"), settings);
        Assert.Contains("pending.md", (await LinkedDiff()).Untracked);
        Seed(".git/config", "[extensions]\nworktreeConfig = true\n");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => LinkedDiff());
        Assert.DoesNotContain("unreviewed", error.ToString());
    }

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task LinkedNestedCheckoutCannotExposeAFormerlyTrackedFile()
    {
        await CreateLinkedAsync();
        string nested = Path.Join(Linked, "nested");
        File.WriteAllText(Path.Join(nested, ".git"), "gitdir: ../elsewhere");
        File.WriteAllText(Path.Join(nested, "child.md"), "never show sibling text");
        File.WriteAllText(Path.Join(nested, "untracked.md"), "never show sibling text");
        var report = await LinkedDiff(GitChangeMode.All);
        Assert.True(report.Truncated);
        Assert.DoesNotContain("never show", report.Diff);
        Assert.DoesNotContain("nested", report.Stat);
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int MakeGitLink(string original, string alias);
}
