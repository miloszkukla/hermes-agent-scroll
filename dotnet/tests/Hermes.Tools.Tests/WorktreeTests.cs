using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

// The synthetic repository needs no Git executable. All files and profiles belong to this disposable fixture.
public sealed partial class WorktreeTests : ToolFixture
{
    private string Git => Path.Join(Workspace, ".git");
    private string Sibling => Path.Join(Root, "another checkout");
    private string Admin => Path.Join(Git, "worktrees", "sample");
    private GitWorktrees Open() => new(Home);
    private int _width = 20;
    private string _commit = "";

    private string Object(string kind, byte[] payload) => WorktreeFixture.WriteObject(Workspace, kind, payload, _width == 32);

    private void Init(string path = "report.md", string body = "Status\n", string mode = "100644", bool sha256 = false)
    {
        _width = sha256 ? 32 : 20;
        _commit = WorktreeFixture.Create(Workspace, path, body, mode, sha256);
    }

    private void Register(bool relative = false) => WorktreeFixture.Register(Workspace, Sibling, relative);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WorktreeListAndAuditVerifyTheActualCommitAndBothRoutes(bool relative, bool sha256)
    {
        Init(sha256: sha256);
        Register(relative);
        File.WriteAllText(Path.Join(Admin, "locked"), "Private reason");
        var api = Open();
        var report = await api.ListAsync(Workspace, Deny, Token);
        Assert.True(report.Complete);
        Assert.Equal(2, report.Worktrees.Count);
        var main = report.Worktrees[0];
        Assert.Equal("main", main.Id);
        Assert.Equal("main", main.Branch);
        Assert.True(main.Main && main.Current);
        Assert.Equal(_commit, main.Commit);
        Assert.Equal(WorktreeState.Verified, main.State);
        var sibling = report.Worktrees[1];
        Assert.Equal(Sibling, sibling.Path);
        Assert.Equal("linked/sample", sibling.Id);
        Assert.True(sibling.Locked);
        Assert.Equal(_commit, sibling.Commit);
        Assert.Null(sibling.Branch);
        Assert.Equal(WorktreeState.Registered, sibling.State);
        Assert.DoesNotContain("Private reason", JsonSerializer.Serialize(report));
        List<ApprovalRequest> reviews = [];
        Task<bool> Approve(ApprovalRequest request, CancellationToken token)
        {
            reviews.Add(request);
            return Task.FromResult(true);
        }
        var audit = await api.AuditAsync(Sibling, "main", Approve, Token);
        Assert.Equal(WorktreeState.Clean, audit.Worktree.State);
        Assert.Equal(["inspect_worktree_registry", "audit_worktree"], reviews.Select(r => r.ToolName));
        Assert.Contains(Admin, reviews[0].Details);
        Assert.Contains(Workspace, reviews[1].Details);
        Assert.Equal(0, audit.Staged);
        Assert.Equal(0, audit.Unstaged);
        Assert.Equal(0, audit.Untracked);
    }

    [Theory]
    [InlineData("report.md", false)]
    [InlineData("nested/report.md", true)]
    public async Task WorktreeCreationUsesTheReviewedCommitWithoutCopyingLocalEdits(string path, bool sha256)
    {
        Init(path, sha256: sha256);
        var api = Open();
        Seed(path, "Do not copy this edit.\n");
        Seed("local.md", "Never copy untracked files.");
        byte[] source = File.ReadAllBytes(Path.Join(Git, "index"));
        var plan = await api.ReviewCreateAsync(Workspace, "review", Token);
        Assert.False(Directory.Exists(Path.Join(Git, "worktrees")));
        Assert.False(Directory.Exists(Path.Join(Workspace, ".worktrees")));
        Assert.Contains(_commit, plan.Approval.Details);
        Assert.Contains(plan.Path, plan.Approval.Details);
        Assert.Contains("git status", plan.Approval.Details);
        Assert.DoesNotContain("Do not copy", plan.Approval.Details);
        Assert.Null(plan.Branch);
        var result = await api.CreateAsync(plan, Allow, Token);
        Assert.NotNull(result);
        Assert.Equal(_commit, result.Commit);
        Assert.True(result.Locked);
        Assert.Null(result.Branch);
        Assert.Equal("Status\n", File.ReadAllText(Path.Join(plan.Path, path)));
        Assert.False(File.Exists(Path.Join(plan.Path, "local.md")));
        Assert.Equal(source, File.ReadAllBytes(Path.Join(Git, "index")));
        Assert.Equal("Do not copy this edit.\n", File.ReadAllText(Path.Join(Workspace, path)));
        var admin = Path.Join(Git, "worktrees", "review");
        string receipt = File.ReadAllText(Path.Join(admin, "hermes-creation.json"));
        Assert.Contains(receipt, plan.Approval.Details);
        var json = JsonElement.Parse(receipt);
        Assert.Equal(_commit, json.GetProperty("base_commit").GetString());
        Assert.Equal(plan.Path, json.GetProperty("checkout").GetString());
        var audit = await api.AuditAsync(Workspace, result.Id, Allow, Token);
        Assert.Equal(WorktreeState.Clean, audit.Worktree.State);
        Assert.Single(Directory.GetFiles(Path.Join(Git, "refs", "heads")));
        Assert.False(File.Exists(Path.Join(Workspace, ".gitignore")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.CreateAsync(plan, Allow, Token));
    }
}
