using System.IO.Compression;
using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    [Fact]
    public void TierAttributionFollowsOnlyTheSelectedProfilesUsageAndNeverRestoresACard()
    {
        var source = Source;
        using var store = new SessionStore(source.SessionsPath, source.Name);
        using var other = new SessionStore(source.SessionsPath, "other");
        var id = store.Create("Table").Id;
        store.AddTierUsage(id, "exact", new(24, 4, 12) { Tier = new("priority", "priority") });
        store.AddTierUsage(id, "exact", new(3, 5, 1) { Tier = new("normal", "default", true) });
        store.AddTierUsage(id, "exact", new(0, 0) { Tier = new("fast", null, true) });
        store.AddUsage(id, 10, 4, "exact", 3);
        other.AddTierUsage(other.Create().Id, "different-profile", new(17, 15) { Tier = new("ultrafast", "scale") });
        const string prices = """{"models":{"exact":{"input":2,"output":4,"cache_read":1}}}""";
        Write("pricing.json", prices);
        SaveExample();
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        using var restored = new SessionStore(copy.SessionsPath, copy.Name);
        var usage = restored.Usage();
        Assert.Equal(4, usage.Requests);
        Assert.Equal(2, usage.UnknownUsageRequests);
        Assert.Equal(new TokenUsage(37, 13, 16), usage.Totals);
        Assert.Equal(store.Usage().ServiceTiers, usage.ServiceTiers);
        Assert.Equal(store.ServiceTiers(id), restored.ServiceTiers(id));
        Assert.Single(usage.Models);
        Assert.False(File.Exists(UsagePricing.FilePath(copy)));
        File.WriteAllText(UsagePricing.FilePath(copy), prices);
        var estimate = Assert.IsType<UsageEstimate>(UsagePricing.Estimate(copy, usage));
        Assert.Equal(new TokenUsage(10, 4, 3), estimate.Priced);
        Assert.Equal(new TokenUsage(27, 9, 13), estimate.Unpriced);
    }

    [Fact]
    public void AnArchiveFromBeforeTiersRestoresItsOrdinaryUsageWithoutInventingReports()
    {
        var source = Source;
        using (var store = new SessionStore(source.SessionsPath, source.Name))
            store.AddUsage(store.Create().Id, 10, 4, "exact", 3);
        SaveExample();
        string raw = Path.Combine(_root.FullName, "old.db");
        using (var zip = ZipFile.OpenRead(Archive))
            zip.GetEntry("conversations.db")!.ExtractToFile(raw);
        Execute(raw, "DROP TABLE usage_service_tiers");
        ReplacePayload("conversations.db", File.ReadAllBytes(raw));
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        using var restored = new SessionStore(copy.SessionsPath, copy.Name);
        Assert.Empty(restored.Usage().ServiceTiers);
        Assert.Equal(new ModelUsage("exact", new(10, 4, 3), 1), Assert.Single(restored.Usage().Models));
    }

    [Theory]
    [InlineData("UPDATE usage_service_tiers SET requests=2")]
    [InlineData("UPDATE usage_service_tiers SET input_tokens=100")]
    [InlineData("UPDATE usage_service_tiers SET input_tokens=1")]
    [InlineData("UPDATE usage_service_tiers SET cached_tokens=9")]
    [InlineData("UPDATE usage_service_tiers SET output_tokens=0")]
    public void TierCountsMustAgreeWithTheDailyLedgerEvenAfterRepacking(string mutation)
    {
        var source = Source;
        using (var store = new SessionStore(source.SessionsPath, source.Name))
            store.AddTierUsage(store.Create().Id, "model", new(10, 4, 3) { Tier = new("fast", "fast") });
        SaveExample();
        string raw = Path.Combine(_root.FullName, "altered.db");
        using (var zip = ZipFile.OpenRead(Archive))
            zip.GetEntry("conversations.db")!.ExtractToFile(raw);
        Execute(raw, mutation);
        ReplacePayload("conversations.db", File.ReadAllBytes(raw));
        Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        Assert.False(Directory.Exists(Restored));
    }
}
