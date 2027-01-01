namespace Hermes.Tools.Tests;

// The executable is an independent reader of this disposable fixture. Production does not use it.
public sealed partial class GitChangesTests
{
    [Fact(Skip = "Requires Git for a disposable worktree interoperability check.", SkipUnless = nameof(HasGit))]
    public async Task ManagedWorktreeIsCleanLockedAndDetachedAccordingToGit()
    {
        await Init();
        Seed("source.md", "Start here.\n");
        Seed("nested/with spaces.md", "Another file\n");
        Seed(".gitignore", "bin/\n");
        await Git("add", "--", "source.md", "nested", ".gitignore");
        await Git("commit", "-qm", "base");
        string head = await Git("rev-parse", "HEAD");
        string refs = await Git("show-ref");
        Seed("source.md", "Local edit.\n");
        var api = new GitWorktrees(Home);
        var plan = await api.ReviewCreateAsync(Workspace, "review", Token);
        var created = await api.CreateAsync(plan, Allow, Token);
        Assert.NotNull(created);
        Assert.Equal(head, created.Commit);
        Assert.Equal(head, await Git("-C", plan.Path, "rev-parse", "HEAD"));
        Assert.Equal("", await Git("--no-optional-locks", "-C", plan.Path, "status", "--porcelain", "--untracked-files=all"));
        string manifest = await Git("worktree", "list", "--porcelain");
        Assert.Contains("detached\nlocked ", manifest.ReplaceLineEndings("\n"));
        Assert.Equal(refs, await Git("show-ref"));
        Assert.Equal("Local edit.\n", File.ReadAllText(Path.Join(Workspace, "source.md")));
        Assert.Equal("Start here.\n", File.ReadAllText(Path.Join(plan.Path, "source.md")));
        Assert.Equal("Another file\n", File.ReadAllText(Path.Join(plan.Path, "nested", "with spaces.md")));
        Assert.Equal(WorktreeState.Clean, (await api.AuditAsync(Workspace, created.Id, Allow, Token)).Worktree.State);
    }
}
