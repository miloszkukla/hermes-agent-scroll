using System.Globalization;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed class UsagePricingTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesPrices-");
    private readonly SessionStore _store = new(":memory:");
    private readonly Profile _profile;
    private const string Card = """{"models":{"vendor/Exact:v1":{"input":2,"output":4,"cache_read":0.5}}}""";

    public UsagePricingTests() => _profile = new Profile(_root.FullName, "work");

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }

    private UsageEstimate Estimate(string card = Card, UsageReport? report = null)
    {
        UsagePricing.Validate(card);
        File.WriteAllText(UsagePricing.FilePath(_profile), card);
        return Assert.IsType<UsageEstimate>(UsagePricing.Estimate(_profile, report ?? _store.Usage()));
    }

    [Fact]
    public void PricingIsOptInPerProfileAndRefreshesWithoutAffectingCounters()
    {
        _store.AddUsage(_store.Create().Id, 1_000_000, 250_000, "vendor/Exact:v1", 400_000);
        var report = _store.Usage();
        Assert.Null(UsagePricing.Estimate(_profile, report));
        Assert.False(File.Exists(UsagePricing.FilePath(_profile)));
        var price = Estimate();
        Assert.Equal(2.4m, price.AmountUsd);
        Assert.Equal(report.Totals, price.Priced);
        Assert.Equal(new TokenUsage(0, 0), price.Unpriced);
        Assert.False(price.IsPartial);
        var model = Assert.Single(price.Models);
        Assert.Equal("vendor/Exact:v1", model.Model);
        Assert.Equal(price.AmountUsd, model.AmountUsd);
        Assert.False(model.IsPartial);
        Assert.Null(UsagePricing.Estimate(new Profile(_root.FullName, "other"), report));
        var revised = Estimate("""{"models":{"vendor/Exact:v1":{"input":0,"output":0,"cache_read":0}}}""", report);
        Assert.Equal(0m, revised.AmountUsd);
        Assert.Equal(report.Totals, revised.Priced);
        Assert.False(revised.IsPartial);
        Assert.Equal(report.Totals, _store.Usage().Totals);
        File.Delete(UsagePricing.FilePath(_profile));
        Assert.Null(UsagePricing.Estimate(_profile, report));
    }

    [Fact]
    public void NoAliasesOrCurrentModelFallbackForUnattributedOrDifferentlyNamedTraffic()
    {
        string id = _store.Create().Id;
        foreach (var model in new[] { "vendor/exact:v1", "Exact:v1", "vendor/Exact:v2", "vendor/Exact:v1:free", "" })
            _store.AddUsage(id, 12, 3, model, 4);
        _store.SetModel(id, "vendor/Exact:v1");
        var price = Estimate();
        Assert.Null(price.AmountUsd);
        Assert.False(price.IsPartial);
        Assert.Equal(new TokenUsage(60, 15, 20), price.Unpriced);
        Assert.Equal(5, price.Models.Count);
        Assert.All(price.Models, model => Assert.Null(model.AmountUsd));
        Assert.DoesNotContain("vendor/Exact:v1\"", JsonSerializer.Serialize(price));
        var counts = Estimate(report: _store.Usage(countsOnly: true));
        Assert.Null(counts.AmountUsd);
        Assert.Equal(price.Unpriced, counts.Unpriced);
        Assert.Empty(counts.Models);
    }

    [Fact]
    public void MissingRatesExcludeOnlyTheAffectedBucketsWithCacheCountedOnce()
    {
        string id = _store.Create().Id;
        _store.AddUsage(id, 70, 20, "A", 30);
        _store.AddUsage(id, 50, 5, "a", 10);
        _store.AddUsage(id, 20, 3, "missing", 10);
        var price = Estimate("""{"models":{"A":{"input":2},"a":{"cache_read":0.5,"output":0}}}""");
        Assert.True(price.IsPartial);
        Assert.Equal(0.000085m, price.AmountUsd);
        Assert.Equal(new TokenUsage(50, 5, 10), price.Priced);
        Assert.Equal(new TokenUsage(90, 23, 40), price.Unpriced);
        Assert.Equal(new ModelEstimate("A", 0.00008m, new(40, 0), new(30, 20, 30)), price.Models[0]);
        Assert.Equal(new ModelEstimate("a", 0.000005m, new(10, 5, 10), new(40, 0)), price.Models[1]);
        Assert.True(price.Models[0].IsPartial);
        Assert.True(price.Models[1].IsPartial);
        Assert.False(price.Models[2].IsPartial);
        Assert.Null(price.Models[2].AmountUsd);
    }

    [Fact]
    public void UtcBoundsLimitEstimatesAndUndatedCountersRemainUnpricedOnlyInAllTime()
    {
        var old = _store.ImportJson("""
            {"id":"old","model":"vendor/Exact:v1","input_tokens":8,"output_tokens":7,"messages":[]}
            """);
        var first = new DateTimeOffset(2027, 1, 1, 1, 30, 0, TimeSpan.FromHours(2));
        _store.AddUsage(old.Id, 30, 20, "vendor/Exact:v1", 10, first);
        _store.AddUsage(old.Id, 10, 1, "vendor/Exact:v1", 0, first.AddMinutes(30));
        _store.Archive(old.Id, true);
        var all = Estimate();
        Assert.True(all.IsPartial);
        Assert.Equal(0.000149m, all.AmountUsd);
        Assert.Equal(new TokenUsage(8, 7), all.Unpriced);
        var day = new DateOnly(2026, 12, 31);
        var selected = Estimate(report: _store.Usage(day, day));
        Assert.Equal(0.000125m, selected.AmountUsd);
        Assert.False(selected.IsPartial);
        Assert.Equal(new TokenUsage(0, 0), selected.Unpriced);
        Assert.Equal(0.000024m, Estimate(report: _store.Usage(from: day.AddDays(1))).AmountUsd);
        Assert.Equal(selected.AmountUsd, Estimate(report: _store.Usage(through: day)).AmountUsd);
        var empty = Estimate(report: _store.Usage(through: day.AddDays(-1)));
        Assert.Null(empty.AmountUsd);
        Assert.Equal(new TokenUsage(0, 0), empty.Unpriced);
        Assert.False(empty.IsPartial);
    }

    [Fact]
    public void CorruptCacheDetailsNeverLeadToNegativeInputOrDoubleCounting()
    {
        _store.AddUsage(_store.Create().Id, 2, 8, "vendor/Exact:v1", 20);
        var price = Estimate();
        Assert.True(price.IsPartial);
        Assert.Equal(new TokenUsage(0, 8), price.Priced);
        Assert.Equal(new TokenUsage(2, 0, 20), price.Unpriced);
        Assert.Equal(0.000032m, price.AmountUsd);
        var inconsistent = _store.Usage() with { Totals = new(0, 0) };
        Assert.Throws<InvalidDataException>(() => UsagePricing.Estimate(_profile, inconsistent));
    }

    [Fact]
    public void TinyChargesAccumulateBeforeRoundingAndZeroIsNeverAssumed()
    {
        string id = _store.Create().Id;
        _store.AddUsage(id, 1, 1, "small");
        _store.AddUsage(id, 1, 1, "other");
        var price = Estimate("""{"models":{"small":{"input":0.00000001,"output":40},"other":{"input":40,"output":0}}}""");
        Assert.Equal(0.00008000000001m, price.AmountUsd);
        Assert.Equal("~$0.0001", UsagePricing.Format(price.AmountUsd));
        Assert.All(price.Models, m => Assert.Equal("~$<0.0001", UsagePricing.Format(m.AmountUsd)));
        Assert.Null(Estimate("""{"models":{}}""").AmountUsd);
        var explicitZero = Estimate("""{"models":{"small":{"input":0}}}""");
        Assert.Equal(0m, explicitZero.AmountUsd);
        Assert.True(explicitZero.IsPartial);
    }

    [Fact]
    public void LargeCountersAvoidIntegerMultiplicationAndTokenSumOverflow()
    {
        _store.AddUsage(_store.Create().Id, long.MaxValue, long.MaxValue, "full", long.MaxValue - 1);
        var estimate = Estimate("""{"models":{"full":{"input":1000000,"output":1000000,"cache_read":1000000}}}""");
        Assert.Equal(2m * long.MaxValue, estimate.AmountUsd);
        Assert.Equal(new TokenUsage(long.MaxValue, long.MaxValue, long.MaxValue - 1), estimate.Priced);
        Assert.False(estimate.IsPartial);
    }

    [Theory]
    [InlineData(null, "Unpriced")]
    [InlineData("0", "$0.00")]
    [InlineData("0.00005", "~$<0.0001")]
    [InlineData("0.000051", "~$0.0001")]
    [InlineData("0.00465", "~$0.0046")]
    [InlineData("0.00475", "~$0.0048")]
    [InlineData("0.00999", "~$0.0100")]
    [InlineData("0.01", "~$0.01")]
    [InlineData("1.235", "~$1.24")]
    [InlineData("1.245", "~$1.24")]
    public void LabelsUseMainRoundingAndInvariantDollarNotation(string? value, string expected)
    {
        decimal? amount = value == null ? null : decimal.Parse(value, CultureInfo.InvariantCulture);
        Assert.Equal(expected, UsagePricing.Format(amount));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"models":{}} trailing""")]
    [InlineData("""{"models":{},"models":{}}""")]
    [InlineData("""{"models":{"A":{"input":1},"A":{"output":1}}}""")]
    [InlineData("""{"models":{"A":{"input":1,"\u0069nput":2}}}""")]
    [InlineData("""{"models":{"A":{"Input":1}}}""")]
    [InlineData("""{"models":{"A":{"cache_write":1}}}""")]
    [InlineData("""{"models":{"A":{"input":1}},"currency":"EUR"}""")]
    [InlineData("""{"models":{"A":{"input":-1}}}""")]
    [InlineData("""{"models":{"A":{"input":1000001}}}""")]
    [InlineData("""{"models":{"A":{"input":0.000000001}}}""")]
    [InlineData("""{"models":{"A":{"input":1e-100}}}""")]
    [InlineData("""{"models":{"A":{"input":"2"}}}""")]
    [InlineData("""{"models":{"A":{"input":true}}}""")]
    [InlineData("""{"models":{"A":{"input":null}}}""")]
    [InlineData("""{"models":{"A":{}}}""")]
    [InlineData("""{"models":{"":{"input":1}}}""")]
    [InlineData("""{"models":{" A":{"input":1}}}""")]
    [InlineData("""{"models":{"A\nB":{"input":1}}}""")]
    [InlineData("""{"models":{"\ud800":{"input":1}}}""")]
    public void InvalidCardsNeverPartiallyApply(string json)
    {
        Assert.Throws<InvalidDataException>(() => UsagePricing.Validate(json));
        File.WriteAllText(UsagePricing.FilePath(_profile), json);
        Assert.Throws<InvalidDataException>(() => UsagePricing.Estimate(_profile, _store.Usage()));
    }

    [Fact]
    public void InvalidValuesStayOutOfErrorsAndOversizedFilesAreRejected()
    {
        const string marker = "sensitive-test-marker";
        var error = Assert.Throws<InvalidDataException>(() => UsagePricing.Validate(
            """{"models":{"sensitive-test-marker":{"input":"sensitive-test-marker"}}}"""));
        Assert.DoesNotContain(marker, error.ToString());
        string large = Card.PadRight(256 * 1024 + 1);
        Assert.Throws<InvalidDataException>(() => UsagePricing.Validate(large));
        string path = UsagePricing.FilePath(_profile);
        File.WriteAllText(path, large);
        Assert.Throws<InvalidDataException>(() => UsagePricing.Estimate(_profile, _store.Usage()));
        File.WriteAllBytes(path, [0xff, 0x7a, 0x80]);
        Assert.Throws<InvalidDataException>(() => UsagePricing.Estimate(_profile, _store.Usage()));
        File.WriteAllText(path, Card, Encoding.UTF8);
        Assert.NotNull(UsagePricing.Estimate(_profile, _store.Usage()));
    }

    [Fact]
    public void CardBoundsApplyToDecodedIdsAndUtf8Bytes()
    {
        string CardOf(int count, int width) => JsonSerializer.Serialize(new
        {
            models = Enumerable.Range(0, count).ToDictionary(n => n.ToString(CultureInfo.InvariantCulture).PadLeft(width, 'x'),
                _ => new { input = 1 })
        });
        UsagePricing.Validate(CardOf(1024, 5));
        UsagePricing.Validate(CardOf(1, 512));
        Assert.Throws<InvalidDataException>(() => UsagePricing.Validate(CardOf(1025, 5)));
        Assert.Throws<InvalidDataException>(() => UsagePricing.Validate(CardOf(1, 513)));
        string wide = Card.Replace("Exact", "海", StringComparison.Ordinal).PadRight(256 * 1024);
        Assert.Throws<InvalidDataException>(() => UsagePricing.Validate(wide));
    }

    [Fact]
    public void PriceFileCannotRedirectToAnotherProfile()
    {
        if (OperatingSystem.IsWindows()) return;
        var other = new Profile(_root.FullName, "other");
        File.WriteAllText(UsagePricing.FilePath(other), Card);
        File.CreateSymbolicLink(UsagePricing.FilePath(_profile), UsagePricing.FilePath(other));
        Assert.Throws<InvalidDataException>(() => UsagePricing.Estimate(_profile, _store.Usage()));
    }
}
