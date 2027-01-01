namespace Hermes.Tools.Tests;

public sealed partial class CuratorTests
{
    private SkillCurator Interrupted(bool moved) => new(Home, clock: _time)
    {
        MoveCheckpoint = after =>
        {
            if (moved == after) throw new IOException("Synthetic interruption");
        }
    };

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CuratorRecoveryOnlySettlesAnExistingReceiptAndNeverReplaysTheMove(bool restore, bool moved)
    {
        var curator = Library();
        string target = "digest";
        if (restore)
        {
            Assert.True(await Change(curator, CuratorAction.Archive, target));
            target = Assert.Single(curator.Inspect(Token).Archives).Id;
        }
        var interrupted = Interrupted(moved);
        var action = restore ? CuratorAction.Restore : CuratorAction.Archive;
        await Assert.ThrowsAsync<IOException>(() => Change(interrupted, action, target));
        var receipt = File.ReadAllBytes(Policy);
        bool original = moved == restore;
        Assert.Equal(original, Directory.Exists(Folder));
        string? stored = Directory.GetDirectories(Archives).SingleOrDefault();
        Assert.Equal(!original, stored != null);
        string guide = Path.Join(original ? Folder : stored!, "SKILL.md");
        var identity = FileAccessPolicy.Stamp(guide);
        var restart = Open();
        var status = restart.Inspect(Token);
        Assert.False(status.Complete);
        Assert.True(status.CanRecover, string.Join(" ", status.Issues));
        Assert.NotEmpty(status.Issues);
        Assert.Throws<InvalidOperationException>(() => restart.Review(CuratorAction.Pause, token: Token));
        var review = restart.Review(CuratorAction.Recover, token: Token);
        Assert.Equal("curator_recover", review.Approval.ToolName);
        Assert.Contains("never move files", review.Approval.Details);
        Assert.False(await restart.ApplyAsync(review, Deny, Token));
        Assert.Equal(receipt, File.ReadAllBytes(Policy));
        Assert.True(await Change(Open(), CuratorAction.Recover));
        Assert.Equal(original, Directory.Exists(Folder));
        Assert.Equal(stored, Directory.GetDirectories(Archives).SingleOrDefault());
        Assert.Equal(identity, FileAccessPolicy.Stamp(guide));
        var done = Open().Inspect(Token);
        Assert.True(done.Complete);
        Assert.False(done.CanRecover);
        Assert.Equal(original, done.Archives.Count == 0);
        Assert.Throws<InvalidOperationException>(() => restart.Review(CuratorAction.Recover, token: Token));
    }

    [Theory]
    [InlineData("lost")]
    [InlineData("duplicate")]
    [InlineData("content")]
    [InlineData("identity")]
    [InlineData("category")]
    [InlineData("usage")]
    [InlineData("bundle")]
    public async Task CuratorRecoveryFailsClosedWhenTheEvidenceIsAmbiguous(string changed)
    {
        Library();
        await Assert.ThrowsAsync<IOException>(() => Change(Interrupted(true), CuratorAction.Archive, "digest"));
        string stored = Assert.Single(Directory.GetDirectories(Archives));
        string main = Path.Join(stored, "SKILL.md");
        switch (changed)
        {
            case "lost": Directory.Move(stored, Path.Join(Root, "lost")); break;
            case "duplicate":
                Directory.CreateDirectory(Folder);
                File.Copy(main, Path.Join(Folder, "SKILL.md"));
                break;
            case "content": File.AppendAllText(main, "new text"); break;
            case "identity":
                File.Move(main, Path.Join(Root, "displaced"));
                File.Copy(Path.Join(Root, "displaced"), main);
                break;
            case "category":
                string parent = Path.GetDirectoryName(Folder)!;
                Directory.Move(parent, parent + "-moved");
                Directory.CreateDirectory(parent);
                break;
            case "usage": File.WriteAllText(Ledger, "{}"); break;
            case "bundle": Bundle("reports/digest"); break;
        }
        var marker = File.ReadAllBytes(Policy);
        var curator = Open();
        var status = curator.Inspect(Token);
        Assert.False(status.Complete);
        Assert.False(status.CanRecover);
        Assert.Throws<InvalidOperationException>(() => curator.Review(CuratorAction.Recover, token: Token));
        Assert.Equal(marker, File.ReadAllBytes(Policy));
        Assert.Equal(changed == "duplicate", Directory.Exists(Folder));
    }

    [Fact]
    public async Task CuratorLastMinuteDestinationCannotBeMergedOrReplaced()
    {
        Library();
        string destination = "";
        var curator = new SkillCurator(Home, clock: _time)
        {
            MoveCheckpoint = _ => Directory.CreateDirectory(destination)
        };
        var review = curator.Review(CuratorAction.Archive, "digest", Token);
        destination = Path.Join(Archives, review.ArchiveId);
        await Assert.ThrowsAsync<IOException>(() => curator.ApplyAsync(review, Allow, Token));
        Assert.Empty(Directory.GetFileSystemEntries(destination));
        Assert.True(File.Exists(Path.Join(Folder, "SKILL.md")));
        Assert.False(Open().Inspect(Token).CanRecover);
    }

    private void Bundle(string member)
    {
        string folder = Directory.CreateDirectory(Path.Join(Home, "skill-bundles")).FullName;
        File.WriteAllText(Path.Join(folder, "reports.yaml"), $"name: Reports\nskills:\n  - {member}\n");
    }
}
