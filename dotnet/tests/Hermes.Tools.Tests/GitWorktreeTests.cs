using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed partial class GitChangesTests
{
    private string Linked => Path.Join(Root, "linked checkout");
    private string CommonGit => Path.Join(Workspace, ".git");
    private string DotGit => Path.Join(Linked, ".git");
    private string AdminGit => Path.GetFullPath(File.ReadAllText(DotGit)["gitdir: ".Length..].TrimEnd(), Linked);

    private Task<GitChangesReport> LinkedDiff(GitChangeMode mode = GitChangeMode.Working,
        ApprovalHandler? approve = null, string[]? paths = null, bool statOnly = false) =>
        GitChanges.ReadAsync(Linked, mode, paths, statOnly, Home, null, Token, approve ?? Allow);

    private async Task CreateLinkedAsync(bool relative = false, bool detached = false, bool sha256 = false)
    {
        if (sha256) await Git("init", "--initial-branch=main", "--object-format=sha256");
        else await Init();
        Seed("source.md", "shared base\n");
        Seed("nested/child.md", "tracked nested\n");
        await Git("add", ".");
        await Git("commit", "-qm", "base");
        var version = (await Git("version")).Split(' ')[2].Split('.');
        bool nativeRelative = relative && int.TryParse(version[1], out int minor) && minor >= 53;
        var options = new List<string> { "worktree", "add", "-q" };
        if (nativeRelative) options.Add("--relative-paths");
        if (detached) options.Add("--detach");
        else options.AddRange(["-b", "worktree-branch"]);
        options.Add(Linked);
        await Git(options.ToArray());
        if (relative && !nativeRelative)
        {
            // Exercise the same relative layout on older fixture generators.
            var admin = AdminGit;
            File.WriteAllText(DotGit, "gitdir: " + Path.GetRelativePath(Linked, admin) + "\n");
            File.WriteAllText(Path.Join(admin, "gitdir"), Path.GetRelativePath(admin, DotGit) + "\n");
        }
    }

    [Theory(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LinkedWorkingStagedAndAllUseOnlyTheSelectedCheckout(bool relative, bool packed)
    {
        await CreateLinkedAsync(relative);
        Seed("source.md", "primary history must stay out\n");
        await Git("commit", "-qam", "independent primary change");
        Seed("source.md", "primary index must stay out\n");
        await Git("add", "source.md");
        Seed("source.md", "primary working file must stay out\n");
        Seed("primary-only.md", "unrelated checkout");
        string source = Path.Join(Linked, "source.md");
        File.WriteAllText(source, "linked stage\n");
        await Git("-C", Linked, "add", "source.md");
        if (packed)
        {
            await Git("pack-refs", "--all");
            await Git("gc", "--quiet");
        }
        File.WriteAllText(source, "linked working\n");
        File.WriteAllText(Path.Join(Linked, "new.md"), "linked untracked\n");
        // No subsequent Git process. A fallback to the primary checkout's HEAD or index would fail.
        File.WriteAllText(Path.Join(CommonGit, "HEAD"), "invalid main HEAD");
        File.WriteAllText(Path.Join(CommonGit, "index"), "invalid main index");

        var requests = new List<ApprovalRequest>();
        Task<bool> Review(ApprovalRequest request, CancellationToken token)
        {
            Assert.Equal(Token, token);
            requests.Add(request);
            return Task.FromResult(true);
        }
        var working = await LinkedDiff(approve: Review);
        var staged = await LinkedDiff(GitChangeMode.Staged, Review);
        var all = await LinkedDiff(GitChangeMode.All, Review);
        Assert.Equal(3, requests.Count);
        Assert.All(requests, request =>
        {
            Assert.Equal("inspect_worktree", request.ToolName);
            Assert.Contains(Linked, request.Details);
            Assert.Contains(AdminGit, request.Details);
            Assert.Contains(CommonGit, request.Details);
            Assert.DoesNotContain("primary history", request.Details);
        });
        Assert.Contains("-linked stage\n+linked working", working.Diff);
        Assert.Contains("-shared base\n+linked stage", staged.Diff);
        Assert.Contains("-shared base\n+linked working", all.Diff);
        Assert.Equal(["new.md"], working.Untracked);
        Assert.Equal(["new.md"], all.Untracked);
        Assert.Empty(staged.Untracked);
        Assert.All(new[] { working, staged, all }, result =>
        {
            Assert.False(result.Truncated);
            Assert.DoesNotContain("primary", result.Stat + result.Diff);
            Assert.DoesNotContain("worktrees/", result.Stat + result.Diff);
        });
    }

    [Theory(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkedDetachedHeadsAndLiteralFiltersUseSharedObjects(bool sha256)
    {
        await CreateLinkedAsync(detached: true, sha256: sha256);
        File.WriteAllText(Path.Join(Linked, "source.md"), "detached edit\n");
        File.WriteAllText(Path.Join(Linked, "another.md"), "extra");
        var report = await LinkedDiff(GitChangeMode.All, paths: ["source.md"]);
        Assert.Contains("-shared base\n+detached edit", report.Diff);
        Assert.Empty(report.Untracked);
        var stat = await LinkedDiff(GitChangeMode.All, paths: ["source.md"], statOnly: true);
        Assert.Equal(report.Stat, stat.Stat);
        Assert.Empty(stat.Diff);
    }

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task OnlyAnExplicitReviewEnablesLinkedInspection()
    {
        await CreateLinkedAsync();
        Assert.True((await GitChanges.ReadAsync(Workspace, profileHome: Home, token: Token, approve: UnexpectedGitReview)).Empty);
        await Assert.ThrowsAsync<InvalidOperationException>(() => GitChanges.ReadAsync(Linked, profileHome: Home, token: Token));
        // Bad shared config and a missing index cannot be inspected if consent was declined.
        File.WriteAllText(Path.Join(CommonGit, "config"), "[core]\nbare = true\n");
        File.Delete(Path.Join(AdminGit, "index"));
        await Assert.ThrowsAsync<GitWorktreeDeclinedException>(() => LinkedDiff(approve: Deny));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GitChanges.ReadAsync(Linked, profileHome: Home, token: cancel.Token, approve: (_, _) =>
            {
                cancel.Cancel();
                return Task.FromResult(true);
            }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => LinkedDiff());
    }

    [Fact(Skip = "Requires Git for fixture creation.", SkipUnless = nameof(HasGit))]
    public async Task LinkedExcludesStayLocalAndNoConfiguredCommandRuns()
    {
        await CreateLinkedAsync();
        string marker = Path.Join(Root, "no-execution");
        string invocation = OperatingSystem.IsWindows() ? $"echo unsafe > {marker}" : $"touch {marker}";
        File.AppendAllText(Path.Join(CommonGit, "info", "exclude"), "shared-ignore.md\n");
        File.WriteAllText(Path.Join(Linked, ".gitignore"), "own-ignore.md\n");
        Seed(".gitignore", "new.md\n");
        File.AppendAllText(Path.Join(CommonGit, "config"), $"[extensions]\nworktreeConfig = true\n[diff]\nexternal = {invocation}\n");
        File.WriteAllText(Path.Join(AdminGit, "config.worktree"), $"[core]\nfsmonitor = {invocation}\n");
        File.WriteAllText(Path.Join(CommonGit, "config.worktree"), "[core]\nbare = true\n");
        foreach (var name in new[] { "new.md", "own-ignore.md", "shared-ignore.md" })
            File.WriteAllText(Path.Join(Linked, name), "local content");
        var report = await LinkedDiff();
        Assert.Contains("new.md", report.Untracked);
        Assert.DoesNotContain("own-ignore.md", report.Untracked);
        Assert.DoesNotContain("shared-ignore.md", report.Untracked);
        Assert.False(File.Exists(marker));
        File.AppendAllText(Path.Join(AdminGit, "config.worktree"), "\n[include]\npath = ../private.cfg\n");
        var limited = await LinkedDiff();
        Assert.True(limited.Truncated);
        Assert.Empty(limited.Untracked);
    }

    private static readonly ApprovalHandler UnexpectedGitReview = (_, _) =>
        throw new Xunit.Sdk.XunitException("This route must not reach a linked-worktree prompt.");
}
