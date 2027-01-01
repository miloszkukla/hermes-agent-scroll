using System.Text;
using System.Text.Json.Nodes;

namespace Hermes.Tools.Tests;

public sealed partial class CuratorTests : ToolFixture
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _time = new();
    private string Ledger => Path.Join(Home, "skills", ".usage.json");
    private string Policy => Path.Join(Home, "curator", "policy.json");
    private string Folder => Path.Join(Home, "skills", "reports", "digest");
    private string Archives => Path.Join(Home, "curator", "archives");
    private SkillCurator Open() => new(Home, clock: _time);

    private JsonObject History(int days = 31) => new()
    {
        ["created_by"] = "agent", ["source"] = "profile", ["state"] = "active", ["use_count"] = 0,
        ["created_at"] = _time.Now.AddDays(-90).ToString("O"), ["last_activity_at"] = _time.Now.AddDays(-days).ToString("O")
    };

    private SkillCurator Library(int days = 31)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Join(Folder, "SKILL.md"), SkillCatalog.Template("digest", "Project report", "Read local status."));
        File.WriteAllText(Ledger, new JsonObject { ["digest"] = History(days) }.ToJsonString());
        return Open();
    }

    private static CuratorSkill Digest(SkillCurator curator)
    {
        var status = curator.Inspect(Token);
        Assert.True(status.Complete, string.Join(" ", status.Issues));
        return Assert.Single(status.Skills, skill => skill.Name == "digest");
    }

    private static Task<bool> Change(SkillCurator curator, CuratorAction action, string? target = null) =>
        curator.ApplyAsync(curator.Review(action, target, Token), Allow, Token);

    [Theory]
    [InlineData(0, CuratorRecommendation.Active)]
    [InlineData(13, CuratorRecommendation.Active)]
    [InlineData(14, CuratorRecommendation.Stale)]
    [InlineData(29, CuratorRecommendation.Stale)]
    [InlineData(30, CuratorRecommendation.Archive)]
    [InlineData(31, CuratorRecommendation.Archive)]
    public void CuratorAgeCutoffsAreInclusiveReadOnlyAndUseRealActivity(int days, CuratorRecommendation recommendation)
    {
        var curator = Library(days);
        var before = File.ReadAllBytes(Ledger);
        var row = Digest(curator);
        Assert.Equal(recommendation, row.Recommendation);
        Assert.Equal(days >= 30, row.CanArchive);
        Assert.True(row.CanPin);
        Assert.Equal(_time.Now.AddDays(-days), row.LastActivity);
        Assert.Equal("reports", row.Category);
        Assert.False(File.Exists(Policy));
        Assert.False(Directory.Exists(Archives));
        Assert.Equal(before, File.ReadAllBytes(Ledger));
        if (days < 30) Assert.Throws<InvalidOperationException>(() => curator.Review(CuratorAction.Archive, "digest", Token));
    }

    [Fact]
    public async Task CuratorMovesEveryByteAndRestoresTheExactCategoryWithFreshActivity()
    {
        var curator = Library();
        var ledger = File.ReadAllBytes(Ledger);
        string sub = Directory.CreateDirectory(Path.Join(Folder, "references", "nested")).FullName;
        var body = Encoding.UTF8.GetPreamble().Concat("private directions\r\n"u8.ToArray()).ToArray();
        File.WriteAllBytes(Path.Join(sub, "notes.md"), body);
        Directory.CreateDirectory(Path.Join(Folder, "assets"));
        var review = curator.Review(CuratorAction.Archive, "reports/digest", Token);
        Assert.Contains("references/nested/notes.md", review.Approval.Details);
        Assert.Contains("assets/", review.Approval.Details);
        Assert.DoesNotContain("private directions", review.Approval.Details);
        Assert.False(Directory.Exists(Archives));
        Assert.True(await curator.ApplyAsync(review, Allow, Token));
        Assert.False(Directory.Exists(Folder));
        var archived = Assert.Single(Open().Inspect(Token).Archives);
        Assert.True(archived.CanRestore, archived.Blocker);
        Assert.Contains(archived.Id, review.Approval.Details);
        Assert.Equal(body, File.ReadAllBytes(Path.Join(Archives, archived.Id, "references", "nested", "notes.md")));
        Assert.Equal(ledger, File.ReadAllBytes(Ledger));
        Assert.True(await Change(Open(), CuratorAction.Pause));
        Assert.True(await Change(Open(), CuratorAction.Restore, archived.Id));
        Assert.Equal(body, File.ReadAllBytes(Path.Join(sub, "notes.md")));
        Assert.True(Directory.Exists(Path.Join(Folder, "assets")));
        Assert.Empty(Open().Inspect(Token).Archives);
        Assert.Equal(ledger, File.ReadAllBytes(Ledger));
        Assert.Equal(CuratorRecommendation.Active, Digest(curator).Recommendation);
        Assert.True(await Change(Open(), CuratorAction.Resume));
        _time.Now = _time.Now.AddDays(30);
        Assert.True(Digest(curator).CanArchive);
        Assert.True(await Change(curator, CuratorAction.Archive, "digest"));
        Assert.NotEqual(archived.Id, Assert.Single(Open().Inspect(Token).Archives).Id);
    }
}
