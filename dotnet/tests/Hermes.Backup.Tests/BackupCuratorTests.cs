using System.IO.Compression;
using System.Text.Json;
using Hermes.Tools;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    [Fact]
    public async Task RestoredGuidesStayProtectedWithoutCopyingCuratorPinsPackagesOrReceipts()
    {
        foreach (var name in new[] { "local-digest", "prior-package", "legacy-lock", "without-record" })
            Write($"skills/reports/{name}/SKILL.md", SkillCatalog.Template(name, "Report", "Local guide"));
        string ledger = Write("skills/.usage.json", """
            {
              "local-digest": {
                "created_by":"agent", "source":"profile", "state":"active", "agent_created":true,
                "use_count":6, "view_count":3, "patch_count":2, "patch_generation":1,
                "created_at":"2020-01-02T03:04:05Z", "last_activity_at":"2020-03-04T00:00:00Z"
              },
              "prior-package":{"created_by":"agent","source":"profile","state":"active","use_count":0,"created_at":"2020-01-01T00:00:00Z"},
              "legacy-lock":{"created_by":"agent","source":"profile","state":"active","use_count":0,"created_at":"2020-01-01T00:00:00Z","locked":true}
            }
            """);
        var curator = new SkillCurator(Source.Home);
        var pin = curator.Review(CuratorAction.Pin, "local-digest", Token);
        Assert.True(await curator.ApplyAsync(pin, (_, _) => Task.FromResult(true), Token));
        var archive = curator.Review(CuratorAction.Archive, "prior-package", Token);
        Assert.True(await curator.ApplyAsync(archive, (_, _) => Task.FromResult(true), Token));
        var before = curator.Inspect(Token);
        Assert.True(Assert.Single(before.Skills, skill => skill.Name == "local-digest").Pinned);
        string receipt = Assert.Single(before.Archives).Id;
        byte[] history = File.ReadAllBytes(ledger);

        var plan = ProfileBackup.Preview(Source, Archive, Token);
        Assert.Contains(plan.Warnings, warning => warning.Contains("Curator", StringComparison.Ordinal));
        ProfileBackup.Create(plan, Token);
        using (var zip = ZipFile.OpenRead(Archive))
        {
            Assert.DoesNotContain(zip.Entries, x => x.FullName.StartsWith("curator/", StringComparison.Ordinal));
            using var stream = zip.GetEntry("skills/.usage.json")!.Open();
            using var portable = JsonDocument.Parse(stream);
            var records = portable.RootElement;
            Assert.Equal("agent", records.GetProperty("local-digest").GetProperty("created_by").GetString());
            Assert.False(records.TryGetProperty("prior-package", out _));
            Assert.DoesNotContain(receipt, records.GetRawText());
        }

        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        Assert.False(Directory.Exists(Path.Combine(copy.Home, "curator")));
        var restored = new SkillCurator(copy.Home);
        var status = restored.Inspect(Token);
        Assert.True(status.Complete, string.Join(" ", status.Issues));
        Assert.Empty(status.Archives);
        Assert.DoesNotContain(status.Skills, skill => skill.Name == "prior-package");
        foreach (var name in new[] { "local-digest", "legacy-lock", "without-record" })
        {
            var skill = Assert.Single(status.Skills, row => row.Name == name);
            Assert.Equal(CuratorRecommendation.Protected, skill.Recommendation);
            Assert.False(skill.CanArchive);
            Assert.Throws<InvalidOperationException>(() => restored.Review(CuratorAction.Archive, name, Token));
        }
        using var import = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(copy.Home, "skills/.usage.json")));
        var row = import.RootElement.GetProperty("local-digest");
        Assert.Equal("import", row.GetProperty("created_by").GetString());
        Assert.True(row.GetProperty("agent_created").GetBoolean());
        Assert.Equal(6, row.GetProperty("use_count").GetInt32());
        Assert.Equal(3, row.GetProperty("view_count").GetInt32());
        Assert.Equal(2, row.GetProperty("patch_count").GetInt32());
        Assert.Equal(1, row.GetProperty("patch_generation").GetInt32());
        Assert.Equal(history, File.ReadAllBytes(ledger));
        Assert.Equal(receipt, Assert.Single(curator.Inspect(Token).Archives).Id);
    }
}
