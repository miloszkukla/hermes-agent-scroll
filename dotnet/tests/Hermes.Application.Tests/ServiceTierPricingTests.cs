using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed class ServiceTierPricingTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesTierPrices-");
    private readonly Profile _profile;
    private readonly SessionStore _store = new(":memory:");
    private readonly string _id;

    public ServiceTierPricingTests()
    {
        _profile = new(_root.FullName);
        _id = _store.Create().Id;
        File.WriteAllText(UsagePricing.FilePath(_profile),
            """{"models":{"exact":{"input":2,"output":4,"cache_read":0.5}}}""");
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }

    private UsageEstimate Estimate(UsageReport? usage = null) =>
        Assert.IsType<UsageEstimate>(UsagePricing.Estimate(_profile, usage ?? _store.Usage()));

    [Theory]
    [InlineData("priority", "priority")]
    [InlineData("priority", "default")]
    [InlineData("ultrafast", "unknown")]
    [InlineData("fast", "fast")]
    [InlineData("fast", null)]
    [InlineData("normal", null)]
    [InlineData("normal", "unknown")]
    [InlineData("normal", "priority")]
    [InlineData("normal", "ultrafast")]
    [InlineData("normal", "flex")]
    [InlineData("normal", "batch")]
    [InlineData("normal", "auto")]
    [InlineData("normal", "scale")]
    public void FastMissingAndInconsistentTiersNeverUseAnOrdinaryRate(string requested, string? reported)
    {
        var usage = new TokenUsage(100, 8, 24) { Tier = new(requested, reported) };
        _store.AddTierUsage(_id, "exact", usage);
        var estimate = Estimate();
        Assert.Null(estimate.AmountUsd);
        Assert.Equal(new TokenUsage(0, 0), estimate.Priced);
        Assert.Equal(new TokenUsage(100, 8, 24), estimate.Unpriced);
        Assert.Equal(estimate.Unpriced, Assert.Single(estimate.Models).Unpriced);
        var direct = new UsageReport(usage, new(0, 0), 1, [], [new("exact", usage, 1)], []);
        Assert.Null(Estimate(direct).AmountUsd);
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("default")]
    [InlineData("standard")]
    public void OnlyCompletedOrdinaryBucketsContributeToTheEstimateWithinTheSelectedDates(string ordinary)
    {
        var day = new DateOnly(2027, 1, 2);
        var now = new DateTimeOffset(2027, 1, 2, 4, 0, 0, TimeSpan.Zero);
        _store.AddUsage(_id, 100, 20, "exact", 20, now);
        _store.AddTierUsage(_id, "exact", new(100, 20, 20) { Tier = new("normal", ordinary) }, now);
        _store.AddTierUsage(_id, "exact", new(12, 3, 5) { Tier = new("normal", ordinary, true) }, now);
        _store.AddTierUsage(_id, "exact", new(10, 4, 9) { Tier = new("priority", "priority") }, now);
        _store.AddTierUsage(_id, "exact", new(2, 3, 1) { Tier = new("fast", null) }, now.AddDays(1));
        var selected = Estimate(_store.Usage(day, day));
        Assert.Equal(0.0005m, selected.AmountUsd);
        Assert.True(selected.IsPartial);
        Assert.True(Assert.Single(selected.Models).IsPartial);
        Assert.Equal(new TokenUsage(200, 40, 40), selected.Priced);
        Assert.Equal(new TokenUsage(22, 7, 14), selected.Unpriced);
        Assert.Equal(new TokenUsage(24, 10, 15), Estimate().Unpriced);
        Assert.Null(Estimate(_store.Usage(day.AddDays(1))).AmountUsd);
        Assert.Null(Estimate(_store.Usage(countsOnly: true)).AmountUsd);
    }

    [Fact]
    public void MissingUsageWithoutTokensStillMakesAnOtherwiseCompleteChargePartial()
    {
        _store.AddUsage(_id, 2, 3, "exact");
        _store.AddTierUsage(_id, "exact", new(0, 0) { Tier = new("fast", null, true) });
        var result = Estimate();
        Assert.True(result.IsPartial);
        Assert.True(Assert.Single(result.Models).IsPartial);
        Assert.Equal(0.000016m, result.AmountUsd);
        Assert.Equal(new TokenUsage(0, 0), result.Unpriced);
    }

    [Fact]
    public void AnUnmatchedOrOversizedTierSubsetCannotSilentlyReceiveAnOrdinaryPrice()
    {
        _store.AddUsage(_id, 7, 2, "exact");
        var report = _store.Usage();
        var tier = new ServiceTierSummary("exact", "priority", "default", new(7, 2), 1, 0);
        foreach (var invalid in new[] { tier with { Model = "other" }, tier with { Totals = new(7, 3) }, tier with { Totals = new(7, 1) },
            tier with { UnknownUsageRequests = 2 }, tier with { Requests = 2 } })
            Assert.Throws<InvalidDataException>(() => Estimate(report with { ServiceTiers = [invalid] }));
    }
}
