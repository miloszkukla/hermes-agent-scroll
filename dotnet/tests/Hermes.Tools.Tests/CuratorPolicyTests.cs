using System.Text.Json.Nodes;

namespace Hermes.Tools.Tests;

public sealed partial class CuratorTests
{
    [Fact]
    public async Task CuratorPinsAndPausePersistWithoutRewritingUsage()
    {
        var curator = Library();
        byte[] history = File.ReadAllBytes(Ledger);
        Assert.True(await Change(curator, CuratorAction.Pin, "digest"));
        var pinned = Digest(Open());
        Assert.True(pinned.Pinned);
        Assert.False(pinned.CanArchive);
        Assert.True(pinned.CanPin);
        Assert.Throws<InvalidOperationException>(() => curator.Review(CuratorAction.Archive, "digest", Token));
        Assert.True(await Change(Open(), CuratorAction.Pause));
        Assert.True(await Change(Open(), CuratorAction.Unpin, "reports/digest"));
        Assert.True(Open().Inspect(Token).Paused);
        Assert.False(Digest(curator).CanArchive);
        Assert.True(await Change(curator, CuratorAction.Resume));
        Assert.True(Digest(Open()).CanArchive);
        Assert.Equal(history, File.ReadAllBytes(Ledger));
        Assert.False(Directory.Exists(Archives));
        Assert.DoesNotContain("last_activity_at", File.ReadAllText(Policy));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Policy));
    }

    [Theory]
    [InlineData(CuratorAction.Pin)]
    [InlineData(CuratorAction.Pause)]
    [InlineData(CuratorAction.Archive)]
    public async Task CuratorApprovalIsExplicitOwnerBoundAndSingleUse(CuratorAction action)
    {
        var curator = Library();
        var review = curator.Review(action, action == CuratorAction.Pause ? null : "digest", Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().ApplyAsync(review, Allow, Token));
        string? tool = null;
        Assert.False(await curator.ApplyAsync(review, (approval, _) =>
        {
            tool = approval.ToolName;
            return Task.FromResult(false);
        }, Token));
        Assert.Equal("curator_" + action.ToString().ToLowerInvariant(), tool);
        await Assert.ThrowsAsync<InvalidOperationException>(() => curator.ApplyAsync(review, Allow, Token));
        Assert.True(Directory.Exists(Folder));
        Assert.False(File.Exists(Policy));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("bad-row")]
    [InlineData("bad-count")]
    [InlineData("negative")]
    [InlineData("no-creation")]
    [InlineData("no-source")]
    [InlineData("no-author")]
    [InlineData("future")]
    [InlineData("bad-time")]
    [InlineData("bad-state")]
    [InlineData("pin")]
    [InlineData("bad-pin")]
    [InlineData("lock")]
    [InlineData("hub")]
    [InlineData("learn")]
    [InlineData("import")]
    [InlineData("bundle")]
    [InlineData("qualified-bundle")]
    public void CuratorProtectsNonAgentOrUncertainOwnershipAndBundleReferences(string mode)
    {
        var curator = Library();
        var record = History();
        switch (mode)
        {
            case "negative": record["patch_count"] = -1; break;
            case "bad-count": record["use_count"] = "0"; break;
            case "no-creation": record.Remove("created_at"); break;
            case "no-author": record.Remove("created_by"); break;
            case "no-source": record.Remove("source"); break;
            case "future": record["last_activity_at"] = _time.Now.AddDays(1).ToString("O"); break;
            case "bad-time": record["last_used_at"] = "not a date"; break;
            case "bad-state": record["state"] = "archived"; break;
            case "pin": record["pinned"] = true; break;
            case "bad-pin": record["pinned"] = "false"; break;
            case "lock": record["locked"] = true; break;
            case "bundle": Bundle("digest"); break;
            case "qualified-bundle": Bundle("reports/digest"); break;
            case "hub" or "learn" or "import": record["created_by"] = mode; break;
        }
        if (mode == "missing") File.Delete(Ledger);
        else if (mode == "bad-row") File.WriteAllText(Ledger, """{"digest":false}""");
        else File.WriteAllText(Ledger, new JsonObject { ["digest"] = record }.ToJsonString());
        var row = Digest(curator);
        Assert.Equal(CuratorRecommendation.Protected, row.Recommendation);
        Assert.NotNull(row.Blocker);
        Assert.False(row.CanArchive);
        Assert.False(row.CanPin);
        Assert.Equal(mode == "pin", row.Pinned);
        Assert.Throws<InvalidOperationException>(() => curator.Review(CuratorAction.Archive, "digest", Token));
        Assert.False(File.Exists(Policy));
    }

    [Fact]
    public void CuratorNeverArchivesPackagedGuidesOrTheirLocalOverrides()
    {
        var curator = Library();
        var package = curator.Inspect(Token).Skills.First(s => s.Name != "digest");
        Assert.False(package.CanArchive);
        string folder = Directory.CreateDirectory(Path.Join(Home, "skills", package.Name)).FullName;
        File.WriteAllText(Path.Join(folder, "SKILL.md"), SkillCatalog.Template(package.Name, "Override", "Keep."));
        var records = new JsonObject { ["digest"] = History(), [package.Name] = History() };
        File.WriteAllText(Ledger, records.ToJsonString());
        var current = Assert.Single(curator.Inspect(Token).Skills, s => s.Name == package.Name);
        Assert.Equal(CuratorRecommendation.Protected, current.Recommendation);
        Assert.False(current.CanArchive);
        Assert.True(Digest(curator).CanArchive);
    }

    [Theory]
    [InlineData("last_used_at")]
    [InlineData("last_patched_at")]
    [InlineData("last_viewed_at")]
    public void CuratorLatestActivityWinsEvenIfSummaryClockIsStale(string field)
    {
        var curator = Library();
        var row = History();
        row[field] = _time.Now.AddHours(-2).ToString("O");
        File.WriteAllText(Ledger, new JsonObject { ["digest"] = row }.ToJsonString());
        var result = Digest(curator);
        Assert.Equal(CuratorRecommendation.Active, result.Recommendation);
        Assert.Equal(_time.Now.AddHours(-2), result.LastActivity);
    }

    [Fact]
    public async Task CuratorCorruptPolicyIsNeverReinitializedOrSilentlyUnpinned()
    {
        var curator = Library();
        Assert.True(await Change(curator, CuratorAction.Pin, "digest"));
        string policy = File.ReadAllText(Policy);
        foreach (var corrupt in new[] { "{}", "null", policy.Replace("\"version\":1", "\"extra\":0,\"version\":1"),
            policy.Replace("\"version\":1", "\"version\":1,\"version\":1"), policy.Replace("\"version\":1", "\"version\":2") })
        {
            File.WriteAllText(Policy, corrupt);
            var status = curator.Inspect(Token);
            Assert.False(status.Complete);
            Assert.False(status.CanRecover);
            Assert.Throws<InvalidOperationException>(() => curator.Review(CuratorAction.Pause, token: Token));
            Assert.Equal(corrupt, File.ReadAllText(Policy));
        }
    }
}
