using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed partial class CuratorTests
{
    private string Reference(string text = "Before")
    {
        string directory = Directory.CreateDirectory(Path.Join(Folder, "references")).FullName;
        string file = Path.Join(directory, "notes.md");
        File.WriteAllText(file, text);
        return file;
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("replacement")]
    [InlineData("new-file")]
    [InlineData("new-folder")]
    [InlineData("usage")]
    [InlineData("bundle")]
    [InlineData("policy")]
    [InlineData("pin")]
    [InlineData("category")]
    [InlineData("secret")]
    [InlineData("source")]
    public async Task CuratorRejectsChangedSourcesEvenWhenApprovalWasGranted(string change)
    {
        Library();
        string file = Reference();
        string[] secrets = [];
        var curator = new SkillCurator(Home, () => secrets, _time);
        if (change == "policy")
        {
            await Change(curator, CuratorAction.Pause);
            await Change(curator, CuratorAction.Resume);
        }
        var review = curator.Review(CuratorAction.Archive, "digest", Token);
        bool ran = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => curator.ApplyAsync(review, async (_, _) =>
        {
            switch (change)
            {
                case "changed":
                    var time = File.GetLastWriteTimeUtc(file);
                    File.WriteAllText(file, "Edited");
                    File.SetLastWriteTimeUtc(file, time);
                    break;
                case "replacement": Replace(file); break;
                case "new-file": File.WriteAllText(Path.Join(Folder, "LICENSE"), "Added"); break;
                case "new-folder": Directory.CreateDirectory(Path.Join(Folder, "templates")); break;
                case "usage": Replace(Ledger); break;
                case "bundle": Bundle("reports/digest"); break;
                case "policy": Replace(Policy); break;
                case "pin": await Change(Open(), CuratorAction.Pin, "digest"); break;
                case "category":
                    var category = Path.GetDirectoryName(Folder)!;
                    Directory.Move(category, category + "-old");
                    Directory.CreateDirectory(category);
                    Directory.Move(Path.Join(category + "-old", "digest"), Folder);
                    break;
                case "secret": secrets = ["Before"]; break;
                case "source":
                    Directory.Move(Folder, Path.Join(Root, "old"));
                    Directory.CreateDirectory(Folder);
                    foreach (var path in Directory.GetFileSystemEntries(Path.Join(Root, "old")))
                    {
                        string target = Path.Join(Folder, Path.GetFileName(path));
                        if (Directory.Exists(path)) Directory.Move(path, target);
                        else File.Move(path, target);
                    }
                    break;
            }
            ran = true;
            return true;
        }, Token));
        Assert.True(ran);
        Assert.True(File.Exists(file));
        Assert.False(Directory.Exists(Archives));

        void Replace(string path)
        {
            string original = Path.Join(Root, "original");
            File.Move(path, original);
            File.Copy(original, path);
        }
    }

    [Fact]
    public async Task CuratorRechecksTheProposalUnderTheLibraryLease()
    {
        var curator = Library();
        var file = Reference();
        var review = curator.Review(CuratorAction.Archive, "digest", Token);
        Task<bool> waiting;
        using (await LibraryLease.AcquireAsync(new(Home), Token))
        {
            waiting = curator.ApplyAsync(review, Allow, Token);
            Assert.False(waiting.IsCompleted);
            File.WriteAllText(file, "An approved edit landed");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => waiting);
        Assert.Equal("An approved edit landed", File.ReadAllText(file));
        Assert.False(File.Exists(Policy));
    }

    [Theory]
    [InlineData("malformed-usage")]
    [InlineData("ambiguous-usage")]
    [InlineData("incomplete-scan")]
    [InlineData("duplicate")]
    [InlineData("malformed-bundle")]
    [InlineData("symlink")]
    [InlineData("hidden")]
    [InlineData("credential")]
    [InlineData("binary")]
    [InlineData("too-many")]
    [InlineData("oversized")]
    public void CuratorIncompleteScansNeverPermitIndividualMoves(string kind)
    {
        if (kind == "symlink" && OperatingSystem.IsWindows()) return;
        var curator = Library();
        switch (kind)
        {
            case "malformed-usage": File.WriteAllText(Ledger, "{"); break;
            case "ambiguous-usage":
                File.WriteAllText(Ledger, File.ReadAllText(Ledger)[..^1] + ",\"DIGEST\":{\"pinned\":true}}");
                break;
            case "incomplete-scan":
                Directory.CreateDirectory(Path.Join(Home, "skills", "another", "broken"));
                break;
            case "duplicate":
                string copy = Directory.CreateDirectory(Path.Join(Home, "skills", "digest")).FullName;
                File.Copy(Path.Join(Folder, "SKILL.md"), Path.Join(copy, "SKILL.md"));
                break;
            case "malformed-bundle": Bundle("["); break;
            case "symlink": File.CreateSymbolicLink(Path.Join(Folder, "LICENSE"), Reference()); break;
            case "hidden": File.WriteAllText(Path.Join(Folder, ".env"), "hidden"); break;
            case "credential": Reference("api_key = 'sensitive-example'"); break;
            case "binary": File.WriteAllBytes(Reference(), [0, 0xFF, 1]); break;
            case "too-many":
                for (int i = 0; i < 64; i++) File.WriteAllText(Reference() + i, "extra");
                break;
            case "oversized": Reference(new string('x', 256 * 1024 + 1)); break;
        }
        var status = curator.Inspect(Token);
        Assert.False(status.Complete);
        Assert.NotEmpty(status.Issues);
        Assert.DoesNotContain("sensitive-example", string.Join(" ", status.Issues));
        Assert.Throws<InvalidOperationException>(() => curator.Review(CuratorAction.Archive, "digest", Token));
        Assert.False(File.Exists(Policy));
    }

    [Fact]
    public async Task CuratorMissingPolicyCannotResetAPreviouslyPinnedLibrary()
    {
        var curator = Library();
        await Change(curator, CuratorAction.Pin, "digest");
        File.Move(Policy, Policy + ".previous");
        Assert.False(Open().Inspect(Token).Complete);
        Assert.Throws<InvalidOperationException>(() => Open().Review(CuratorAction.Archive, "digest", Token));
        Assert.False(File.Exists(Policy));
    }

    [Theory]
    [InlineData("occupied")]
    [InlineData("elsewhere")]
    [InlineData("category")]
    [InlineData("removed-parent")]
    [InlineData("changed-package")]
    [InlineData("bundle")]
    [InlineData("usage")]
    public async Task CuratorRetainsTheArchiveIfRestorationIsNoLongerSafe(string reason)
    {
        var curator = Library();
        await Change(curator, CuratorAction.Archive, "digest");
        var entry = Assert.Single(curator.Inspect(Token).Archives);
        string stored = Path.Join(Archives, entry.Id);
        var review = curator.Review(CuratorAction.Restore, entry.Id, Token);
        string parent = Path.GetDirectoryName(Folder)!;
        switch (reason)
        {
            case "occupied":
                Directory.CreateDirectory(Folder);
                File.WriteAllText(Path.Join(Folder, "SKILL.md"), SkillCatalog.Template("digest", "Occupied", "Keep this copy."));
                break;
            case "elsewhere":
                string path = Directory.CreateDirectory(Path.Join(Home, "skills", "other", "digest")).FullName;
                File.Copy(Path.Join(stored, "SKILL.md"), Path.Join(path, "SKILL.md"));
                break;
            case "category":
                File.WriteAllText(Path.Join(parent, "SKILL.md"), SkillCatalog.Template("reports", "A guide", "Keep this guide."));
                break;
            case "removed-parent": Directory.Delete(parent); break;
            case "changed-package": File.AppendAllText(Path.Join(stored, "SKILL.md"), "A manual change."); break;
            case "bundle": Bundle("digest"); break;
            case "usage": File.WriteAllText(Ledger, "{}"); break;
        }
        int approvals = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            curator.ApplyAsync(review, (_, _) => Task.FromResult(++approvals > 0), Token));
        Assert.Equal(0, approvals);
        var blocked = Assert.Single(curator.Inspect(Token).Archives);
        Assert.False(blocked.CanRestore);
        Assert.NotNull(blocked.Blocker);
        Assert.Throws<InvalidOperationException>(() => curator.Review(CuratorAction.Restore, entry.Id, Token));
        Assert.True(File.Exists(Path.Join(stored, "SKILL.md")));
        if (reason == "occupied") Assert.Contains("Keep this copy", File.ReadAllText(Path.Join(Folder, "SKILL.md")));
        else Assert.False(Directory.Exists(Folder));
    }

    [Fact]
    public async Task CuratorCancellationBeforeApprovalCompletesNeverMovesFiles()
    {
        var curator = Library();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var review = curator.Review(CuratorAction.Archive, "digest", Token);
        var late = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var apply = curator.ApplyAsync(review, (_, _) => late.Task, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply);
        late.SetResult(true);
        Assert.True(Directory.Exists(Folder));
        Assert.False(File.Exists(Policy));
    }

    private sealed class Proposal : ILibraryInbox
    {
        internal LibraryPlan? Plan { get; private set; }
        public bool Enabled(string area) => area == "skills";
        public ToolResult Stage(LibraryPlan plan, CancellationToken token)
        {
            Plan = plan;
            return new("Staged");
        }
    }

    [Fact]
    public async Task CuratorArchivedGuidesCannotBeRecreatedByAnEarlierStagedEdit()
    {
        var curator = Library();
        var inbox = new Proposal();
        var catalog = new SkillCatalog(Home);
        var patch = JsonSerializer.SerializeToElement(new { action = "patch", name = "digest", old_string = "local status", new_string = "updated status" });
        var result = await catalog.ManageAsync(patch, Deny, Token, inbox: inbox);
        Assert.False(result.IsError, result.Content);
        Assert.NotNull(inbox.Plan);
        await Change(curator, CuratorAction.Archive, "digest");
        await Assert.ThrowsAsync<LibraryConflictException>(() => catalog.ApplyPlanAsync(inbox.Plan, Token));
        Assert.False(Directory.Exists(Folder));
        Assert.True(Assert.Single(curator.Inspect(Token).Archives).CanRestore);
    }
}
