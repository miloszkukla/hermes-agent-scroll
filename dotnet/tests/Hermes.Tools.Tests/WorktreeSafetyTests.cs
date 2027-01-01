using System.Text;
using System.Text.Json;

namespace Hermes.Tools.Tests;

public sealed partial class WorktreeTests
{
    [Theory]
    [InlineData("commondir")]
    [InlineData("gitdir")]
    [InlineData("HEAD")]
    public async Task WorktreeDamagedSelectedRegistrationRetainsAnUnknownCurrentRow(string file)
    {
        Init();
        Register();
        File.Delete(Path.Join(Admin, file));
        var api = Open();
        var report = await api.ListAsync(Sibling, Allow, Token);
        Assert.False(report.Complete);
        var current = Assert.Single(report.Worktrees, entry => entry.Current);
        Assert.Equal("linked/sample", current.Id);
        Assert.Equal(Sibling, current.Path);
        Assert.Null(current.Commit);
        Assert.Null(current.Locked);
        Assert.Equal(WorktreeState.Unknown, current.State);
        var audit = await api.AuditAsync(Sibling, approve: Allow, token: Token);
        Assert.Equal(WorktreeState.Unknown, audit.Worktree.State);
        Assert.Null(audit.Untracked);
    }

    [Fact]
    public async Task WorktreePackedBranchCanSeedExecutableFilesWhileParentAuditSkipsTheNewCheckout()
    {
        Init(mode: "100755");
        File.Delete(Path.Join(Git, "refs", "heads", "main"));
        Seed(".git/packed-refs", _commit + " refs/heads/main\n");
        var api = Open();
        var plan = await api.ReviewCreateAsync(Workspace, "review", Token);
        var created = await api.CreateAsync(plan, Allow, Token);
        Assert.NotNull(created);
        Assert.Equal(_commit, created.Commit);
        string path = Path.Join(plan.Path, "report.md");
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode user = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Assert.Equal(user | UnixFileMode.UserExecute, File.GetUnixFileMode(path));
            Assert.Equal(user, File.GetUnixFileMode(Path.Join(plan.Path, ".git")));
            Assert.Equal(user, File.GetUnixFileMode(Path.Join(Registrations, "review", "index")));
        }
        File.WriteAllText(Path.Join(plan.Path, ".env"), "private");
        var audit = await api.AuditAsync(Workspace, approve: Deny, token: Token);
        Assert.Equal(WorktreeState.Changed, audit.Worktree.State);
        Assert.Equal(1, audit.Untracked);
        Assert.Equal(WorktreeState.Unknown, (await api.AuditAsync(Workspace, created.Id, Allow, Token)).Worktree.State);
    }

    [Fact]
    public async Task WorktreeAuditRejectsAnIntermediateSymlinkInAnOtherwiseReciprocalRoute()
    {
        if (OperatingSystem.IsWindows()) return;
        Init();
        Register();
        string actual = Directory.CreateDirectory(Path.Join(Root, "actual")).FullName;
        Directory.Move(Sibling, Path.Join(actual, "checkout"));
        string link = Path.Join(Root, "redirect");
        Directory.CreateSymbolicLink(link, actual);
        File.WriteAllText(Path.Join(Admin, "gitdir"), Path.Join(link, "checkout", ".git") + "\n");
        var api = Open();
        Assert.True((await api.ListAsync(Workspace, Deny, Token)).Complete);
        var audit = await api.AuditAsync(Workspace, "linked/sample", Allow, Token);
        Assert.Equal(WorktreeState.Unknown, audit.Worktree.State);
        Assert.Null(audit.Staged);
    }

    [Fact]
    public async Task WorktreeRegistryNeverVisitsAnAdvertisedMissingCheckoutUntilApproved()
    {
        Init();
        Register();
        Directory.Move(Sibling, Sibling + "-moved");
        var api = Open();
        var report = await api.ListAsync(Workspace, (_, _) =>
            throw new InvalidOperationException("Unexpected sibling access."), Token);
        Assert.True(report.Complete);
        Assert.Equal(WorktreeState.Registered, report.Worktrees[1].State);
        await Assert.ThrowsAsync<GitWorktreeDeclinedException>(() => api.AuditAsync(Workspace, "linked/sample", Deny, Token));
        var audit = await api.AuditAsync(Workspace, "linked/sample", Allow, Token);
        Assert.Equal(WorktreeState.Missing, audit.Worktree.State);
        Assert.Null(audit.Untracked);
        Assert.False(Directory.Exists(Sibling));
    }

    [Fact]
    public async Task WorktreeExternalRegistryConsentPrecedesMetadataAccessAndCannotGrantSiblingAccess()
    {
        Init();
        Register();
        var api = Open();
        var requests = new List<string>();
        await Assert.ThrowsAsync<GitWorktreeDeclinedException>(() => api.AuditAsync(Sibling, "main", (request, _) =>
        {
            requests.Add(request.ToolName);
            return Task.FromResult(request.ToolName == "inspect_worktree_registry");
        }, Token));
        Assert.Equal(["inspect_worktree_registry", "audit_worktree"], requests);
        Directory.Move(Git, Git + "-missing");
        await Assert.ThrowsAsync<GitWorktreeDeclinedException>(() => api.ListAsync(Sibling, Deny, Token));
        await Assert.ThrowsAsync<GitWorktreeDeclinedException>(() => api.ListAsync(Sibling, token: Token));
    }

    [Theory]
    [InlineData("commondir")]
    [InlineData("backlink")]
    [InlineData("head")]
    [InlineData("duplicate-branch")]
    [InlineData("lock")]
    [InlineData("invalid-admin")]
    [InlineData("partial")]
    [InlineData("fake-object")]
    public async Task WorktreePartialRegistryNeverAuthorizesACleanAuditOrCreation(string issue)
    {
        Init();
        Register();
        switch (issue)
        {
            case "commondir": File.WriteAllText(Path.Join(Admin, "commondir"), "../stale\n"); break;
            case "backlink": File.WriteAllText(Path.Join(Admin, "gitdir"), Home + "/.git\n"); break;
            case "head": File.WriteAllText(Path.Join(Admin, "HEAD"), new string('b', 40)); break;
            case "duplicate-branch": File.WriteAllText(Path.Join(Admin, "HEAD"), "ref: refs/heads/main\n"); break;
            case "lock": Seed(".git/index.lock", "busy"); break;
            case "invalid-admin": Seed(".git/worktrees/malformed", "ordinary file"); break;
            case "partial":
                for (int i = 0; i < 65; i++) Directory.CreateDirectory(Path.Join(Git, "worktrees", $"unfinished{i}"));
                break;
            case "fake-object": File.WriteAllText(Path.Join(Git, "objects", _commit[..2], _commit[2..]), "invalid"); break;
        }
        var api = Open();
        var report = await api.ListAsync(Workspace, Deny, Token);
        Assert.False(report.Complete);
        Assert.NotEmpty(report.Issues);
        Assert.DoesNotContain(Home, JsonSerializer.Serialize(report));
        var audit = await api.AuditAsync(Workspace, token: Token);
        Assert.Equal(WorktreeState.Unknown, audit.Worktree.State);
        Assert.Null(audit.Untracked);
        Assert.Null(audit.Unstaged);
        Assert.Null(audit.Staged);
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.ReviewCreateAsync(Workspace, "review", Token));
    }

    [Theory]
    [InlineData("wrong-forward")]
    [InlineData("missing-forward")]
    [InlineData("nested")]
    [InlineData("private")]
    [InlineData("attributes")]
    [InlineData("corrupt-index")]
    [InlineData("missing-index")]
    public async Task WorktreeIncompleteCheckoutOrIndexAlwaysHasUnknownCounts(string issue)
    {
        Init();
        Register();
        switch (issue)
        {
            case "wrong-forward": File.WriteAllText(Path.Join(Sibling, ".git"), "gitdir: ../missing\n"); break;
            case "missing-forward": File.Delete(Path.Join(Sibling, ".git")); break;
            case "nested": Directory.CreateDirectory(Path.Join(Sibling, "inner", ".git")); break;
            case "private": File.WriteAllText(Path.Join(Sibling, ".env"), "private file"); break;
            case "attributes": File.WriteAllText(Path.Join(Sibling, ".gitattributes"), "* text=auto"); break;
            case "corrupt-index": File.WriteAllBytes(Path.Join(Admin, "index"), [1, 2, 3]); break;
            case "missing-index": File.Delete(Path.Join(Admin, "index")); break;
        }
        var api = Open();
        var result = await api.AuditAsync(Workspace, "linked/sample", Allow, Token);
        Assert.Equal(WorktreeState.Unknown, result.Worktree.State);
        Assert.Null(result.Untracked);
        Assert.Null(result.Staged);
        Assert.Null(result.Unstaged);
        Assert.Equal(WorktreeState.Clean, (await api.AuditAsync(Workspace, token: Token)).Worktree.State);
    }

    [Fact]
    public async Task WorktreeAuditUsesTheChosenIndexAndLocalIgnoresWithoutWritingAnyFiles()
    {
        Init();
        Register();
        byte[] replacement = Encoding.UTF8.GetBytes("staged\n");
        var entry = new CheckoutFile("report.md", new("100644", Object("blob", replacement)), replacement);
        File.WriteAllBytes(Path.Join(Admin, "index"), WorktreeRegistry.MakeIndex([entry], _width));
        File.WriteAllText(Path.Join(Sibling, "extra.md"), "Untracked text.");
        File.WriteAllText(Path.Join(Sibling, "hidden.log"), "Ignored.");
        Seed(".git/info/exclude", "*.log\n");
        var api = Open();
        var files = Snapshot();
        var audit = await api.AuditAsync(Workspace, "linked/sample", Allow, Token);
        Assert.Equal(WorktreeState.Changed, audit.Worktree.State);
        Assert.Equal(1, audit.Staged);
        Assert.Equal(1, audit.Unstaged);
        Assert.Equal(1, audit.Untracked);
        Assert.DoesNotContain("Untracked text.", JsonSerializer.Serialize(audit));
        Assert.Equal(WorktreeState.Clean, (await api.AuditAsync(Workspace, token: Token)).Worktree.State);
        Assert.Equal(files, Snapshot());

        (string Path, DateTime Modified, string Bytes)[] Snapshot() =>
            Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                .Select(p => (p, File.GetLastWriteTimeUtc(p), Convert.ToHexString(File.ReadAllBytes(p)))).ToArray();
    }

    [Fact]
    public async Task WorktreeRegistryNeverDisplaysSensitivePathsOrRemoteConfiguration()
    {
        Init();
        Register();
        const string secret = "unpublished-test-marker";
        File.WriteAllText(Path.Join(Admin, "gitdir"), Path.Join(Root, secret, ".git") + "\n");
        File.AppendAllText(Path.Join(Git, "config"), "[remote \"origin\"]\n\turl = https://example.invalid/" + secret + "\n");
        var report = await new GitWorktrees(Home, () => [secret]).ListAsync(Workspace, Deny, Token);
        Assert.False(report.Complete);
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(report));
        Assert.DoesNotContain("example.invalid", JsonSerializer.Serialize(report));
    }

    [Fact]
    public async Task WorktreeLinkedPointerAndRegistryAreRecheckedAcrossBothConsents()
    {
        if (OperatingSystem.IsWindows()) return; // Windows sharing modes may prevent swaps.
        Init();
        Register();
        var api = Open();
        var pointer = Path.Join(Sibling, ".git");
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.ListAsync(Sibling, (_, _) =>
        {
            File.Move(pointer, pointer + "-old");
            File.Copy(pointer + "-old", pointer);
            return Task.FromResult(true);
        }, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.AuditAsync(Workspace, "linked/sample", (_, _) =>
        {
            Directory.Move(Admin, Admin + "-old");
            Directory.CreateDirectory(Admin);
            foreach (string file in Directory.GetFiles(Admin + "-old"))
                File.Copy(file, Path.Join(Admin, Path.GetFileName(file)));
            return Task.FromResult(true);
        }, Token));
    }

    [Fact]
    public async Task WorktreeAuditRejectsSymlinkedCheckoutAndDoesNotFollowItsFiles()
    {
        if (OperatingSystem.IsWindows()) return;
        Init();
        Register();
        Directory.Move(Sibling, Sibling + "-moved");
        Directory.CreateSymbolicLink(Sibling, Sibling + "-moved");
        var api = Open();
        Assert.True((await api.ListAsync(Workspace, Deny, Token)).Complete);
        var audit = await api.AuditAsync(Workspace, "linked/sample", Allow, Token);
        Assert.Equal(WorktreeState.Unknown, audit.Worktree.State);
        Assert.Null(audit.Untracked);
    }
}
