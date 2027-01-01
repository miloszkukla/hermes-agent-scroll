using System.Text.Json;

namespace Hermes.Tools.Tests;

public sealed partial class WorktreeTests
{
    private string Parent => Path.Join(Workspace, ".worktrees");
    private string Registrations => Path.Join(Git, "worktrees");

    [Theory]
    [InlineData("../review")]
    [InlineData(".hidden")]
    [InlineData("feature/thing")]
    [InlineData("branch.lock")]
    [InlineData("busy.")]
    [InlineData("CON")]
    [InlineData("-option")]
    [InlineData("secret\nname")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmno")]
    public async Task WorktreeCreationOnlyAcceptsOnePortableName(string name)
    {
        Init();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().ReviewCreateAsync(Workspace, name, Token));
        Assert.False(Directory.Exists(Parent));
        Assert.False(Directory.Exists(Registrations));
    }

    [Theory]
    [InlineData("tracked")]
    [InlineData("index")]
    [InlineData("unsupported-config")]
    [InlineData("attributes")]
    [InlineData("existing")]
    [InlineData("locked")]
    [InlineData("collision")]
    [InlineData("nested")]
    [InlineData("incomplete")]
    [InlineData("protected")]
    [InlineData("credential")]
    [InlineData("binary")]
    [InlineData("link")]
    [InlineData("gitlink")]
    [InlineData("lfs")]
    [InlineData("invalid-encoding")]
    public async Task WorktreeCreationRejectsUnreviewableInputsAndOccupiedPaths(string issue)
    {
        switch (issue)
        {
            case "tracked": Init(".worktrees/review/original.md"); break;
            case "attributes": Init(".gitattributes"); break;
            case "protected": Init("nested/.env"); break;
            case "credential": Init(body: "key = \"synthetic-test-secret\"\n"); break;
            case "binary": Init(body: "file\0payload"); break;
            case "link": Init(mode: "120000"); break;
            case "gitlink": Init(mode: "160000"); break;
            case "lfs": Init(body: "version https://git-lfs.github.com/spec/v1\noid sha256:aaaaaaaa\nsize 8\n"); break;
            case "invalid-encoding": Init("n\u0303.md"); break;
            default: Init(); break;
        }
        switch (issue)
        {
            case "unsupported-config": File.AppendAllText(Path.Join(Git, "config"), "[include]\n\tpath = ../other\n"); break;
            case "existing": Directory.CreateDirectory(Path.Join(Parent, "review")); break;
            case "nested": Directory.CreateDirectory(Path.Join(Parent, ".git")); break;
            case "incomplete": Directory.CreateDirectory(Path.Join(Parent, ".hermes-checkout-older")); break;
            case "locked": Seed(".git/locked", "Busy"); break;
            case "collision": Seed(".worktrees/REVIEW/original.md", "Already here"); break;
            case "index":
                var blob = Object("blob", [1]);
                File.WriteAllBytes(Path.Join(Git, "index"), WorktreeRegistry.MakeIndex(
                    [new CheckoutFile(".worktrees/elsewhere", new("100644", blob), [1])], _width));
                break;
        }
        string[] before = Directory.GetFileSystemEntries(Root, "*", SearchOption.AllDirectories).Order().ToArray();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new GitWorktrees(Home, () => ["synthetic-test-secret"]).ReviewCreateAsync(Workspace, "review", Token));
        Assert.DoesNotContain("synthetic-test-secret", error.Message);
        Assert.Equal(before, Directory.GetFileSystemEntries(Root, "*", SearchOption.AllDirectories).Order().ToArray());
    }

    [Fact]
    public async Task WorktreeReviewIsProfileBoundAndConsumedOnDecline()
    {
        Init();
        var api = Open();
        var plan = await api.ReviewCreateAsync(Workspace, "review", Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().CreateAsync(plan, Allow, Token));
        int prompts = 0;
        var declined = await api.CreateAsync(plan, (request, _) =>
        {
            Assert.Equal(plan.Approval, request);
            Assert.Equal("create_worktree", request.ToolName);
            prompts++;
            return Task.FromResult(false);
        }, Token);
        Assert.Null(declined);
        Assert.Equal(1, prompts);
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.CreateAsync(plan, Allow, Token));
        Assert.False(Directory.Exists(Parent));
        Assert.False(Directory.Exists(Registrations));
    }

    [Theory]
    [InlineData("appeared")]
    [InlineData("lock")]
    [InlineData("config")]
    [InlineData("branch")]
    [InlineData("admin")]
    [InlineData("index")]
    [InlineData("head")]
    [InlineData("blob")]
    [InlineData("workspace")]
    [InlineData("secrets")]
    public async Task WorktreeCreationRechecksIdentitiesContentAndCredentialsAfterApproval(string change)
    {
        if (OperatingSystem.IsWindows() && change is "workspace" or "head" or "admin" or "index") return;
        Init();
        Directory.CreateDirectory(Parent);
        Directory.CreateDirectory(Registrations);
        string[] secrets = [];
        var api = new GitWorktrees(Home, () => secrets);
        var plan = await api.ReviewCreateAsync(Workspace, "review", Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.CreateAsync(plan, (_, _) =>
        {
            switch (change)
            {
                case "appeared": Seed(".worktrees/review/user.md", "Keep this"); break;
                case "lock": Seed(".git/HEAD.lock", "busy"); break;
                case "config": File.AppendAllText(Path.Join(Git, "config"), "\n# edit\n"); break;
                case "branch": Seed(".git/refs/heads/main", new string('b', 40)); break;
                case "admin":
                    Directory.Move(Registrations, Registrations + "-old");
                    Directory.CreateDirectory(Registrations);
                    break;
                case "index": Replace("index"); break;
                case "head": Replace("HEAD"); break;
                case "blob":
                    string id = Object("blob", "Status\n"u8.ToArray());
                    File.Delete(Path.Join(Git, "objects", id[..2], id[2..]));
                    break;
                case "workspace":
                    Directory.Move(Workspace, Workspace + "-old");
                    Directory.CreateDirectory(Workspace);
                    break;
                case "secrets": secrets = ["new-credential"]; break;
            }
            return Task.FromResult(true);
        }, Token));
        Assert.False(Directory.Exists(Path.Join(Registrations, "review")));
        if (change == "appeared") Assert.Equal("Keep this", File.ReadAllText(Path.Join(plan.Path, "user.md")));
        else Assert.False(Directory.Exists(plan.Path));

        void Replace(string name)
        {
            string path = Path.Join(Git, name);
            File.Move(path, path + "-old");
            File.Copy(path + "-old", path);
        }
    }

    [Theory]
    [InlineData("before")]
    [InlineData("approval")]
    [InlineData("receipt")]
    [InlineData("prepared")]
    [InlineData("registered")]
    public async Task WorktreeCreationHonorsPermissionChangesThroughBothPublications(string phase)
    {
        Init();
        bool allowed = phase != "before";
        int reviews = 0;
        var api = new GitWorktrees(Home, canPublish: () => allowed)
        {
            Checkpoint = checkpoint => { if (checkpoint == phase) allowed = false; }
        };
        var plan = await api.ReviewCreateAsync(Workspace, "review", Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.CreateAsync(plan, (_, _) =>
        {
            reviews++;
            if (phase == "approval") allowed = false;
            return Task.FromResult(true);
        }, Token));
        Assert.Equal(phase == "before" ? 0 : 1, reviews);
        Assert.False(Directory.Exists(plan.Path));
        Assert.Equal(phase == "registered", Directory.Exists(Path.Join(Registrations, "review")));
        if (phase is "before" or "approval")
        {
            Assert.False(Directory.Exists(Parent));
            Assert.False(Directory.Exists(Registrations));
        }
        else Assert.Single(Directory.GetFiles(Registrations, "hermes-creation.json", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("receipt")]
    [InlineData("prepared")]
    [InlineData("registered")]
    public async Task WorktreeInterruptedCreationLeavesReviewedReceiptAndUserStateWithoutReplay(string phase)
    {
        Init();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var api = new GitWorktrees(Home)
        {
            Checkpoint = current =>
            {
                if (current != phase) return;
                if (current != "receipt") File.WriteAllText(Path.Join(Directory.GetDirectories(Parent).Single(), "human.md"), "Keep");
                cancel.Cancel();
            }
        };
        var plan = await api.ReviewCreateAsync(Workspace, "review", Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.CreateAsync(plan, Allow, cancel.Token));
        string directory = Assert.Single(Directory.GetDirectories(Registrations));
        string receipt = File.ReadAllText(Path.Join(directory, "hermes-creation.json"));
        Assert.Contains(receipt, plan.Approval.Details);
        Assert.True(File.Exists(Path.Join(directory, "locked")));
        var record = JsonElement.Parse(receipt);
        Assert.Equal(_commit, record.GetProperty("base_commit").GetString());
        Assert.Equal(plan.Path, record.GetProperty("checkout").GetString());
        Assert.False(Directory.Exists(plan.Path));
        bool publishedAdmin = phase == "registered";
        Assert.Equal(record.GetProperty(publishedAdmin ? "metadata" : "staging_metadata").GetString(), directory);
        if (phase != "receipt")
            Assert.Equal("Keep", File.ReadAllText(Path.Join(record.GetProperty("staging_checkout").GetString(), "human.md")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.CreateAsync(plan, Allow, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.ReviewCreateAsync(Workspace, "review", Token));
        Assert.True(File.Exists(Path.Join(directory, "hermes-creation.json")));
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("replaced")]
    [InlineData("metadata")]
    [InlineData("source-object")]
    [InlineData("appeared")]
    [InlineData("alias")]
    public async Task WorktreePublicationNeverReplacesHumanFilesOrPublishesChangedContent(string issue)
    {
        Init();
        string? changed = null;
        var api = new GitWorktrees(Home)
        {
            Checkpoint = current =>
            {
                if (current != "prepared") return;
                string stage = Directory.GetDirectories(Parent).Single();
                changed = issue switch
                {
                    "extra" => Path.Join(stage, "added.md"),
                    "replaced" => Path.Join(stage, "report.md"),
                    "metadata" => Path.Join(Directory.GetDirectories(Registrations).Single(), "HEAD"),
                    "source-object" => Path.Join(Git, "objects", _commit[..2], _commit[2..]),
                    "appeared" => Path.Join(Parent, "review", "extra.md"),
                    _ => Path.Join(Parent, "REVIEW", "extra.md")
                };
                Directory.CreateDirectory(Path.GetDirectoryName(changed)!);
                File.WriteAllText(changed, "Keep this");
            }
        };
        var plan = await api.ReviewCreateAsync(Workspace, "review", Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.CreateAsync(plan, Allow, Token));
        Assert.NotNull(changed);
        Assert.Equal("Keep this", File.ReadAllText(changed));
        Assert.False(File.Exists(Path.Join(plan.Path, ".git")));
        Assert.False(File.Exists(Path.Join(Registrations, "review", "HEAD")));
        Assert.Single(Directory.GetFiles(Registrations, "hermes-creation.json", SearchOption.AllDirectories));
    }
}
