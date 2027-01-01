using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Cli.Tests;

public sealed class UsageTierTests
{
    private const string Model = "vendor/Exact:v1";
    private const string Prices = """{"models":{"vendor/Exact:v1":{"input":2,"output":4,"cache_read":1}}}""";

    private static SessionStore Seed(CliFixture f)
    {
        var store = new SessionStore(f.Profile.SessionsPath, f.Profile.Name);
        var id = store.Create("Release review").Id;
        store.AddUsage(id, 200_000, 20, Model);
        store.AddTierUsage(id, Model, new TokenUsage(400_000, 40, 100_000) { Tier = new("normal", "default") });
        store.AddTierUsage(id, Model, new TokenUsage(1000, 7, 500) { Tier = new("normal", "default", UnknownUsage: true) });
        store.AddTierUsage(id, Model, new TokenUsage(900_000, 1000) { Tier = new("priority", "priority") });
        store.AddTierUsage(id, Model, new TokenUsage(120_000, 90, 100) { Tier = new("priority", "default") });
        store.AddTierUsage(id, Model, new TokenUsage(0, 0) { Tier = new("priority", null, UnknownUsage: true) });
        return store;
    }

    [Fact]
    public async Task JsonKeepsTiersWithinTheExistingTotalsAndShowsExactlyWhichTokensAreUnpriced()
    {
        using var f = new CliFixture();
        using var store = Seed(f);
        await File.WriteAllTextAsync(UsagePricing.FilePath(f.Profile), Prices, f.Token);
        var report = (await f.Ok("usage", "--limit", "1", "--json")).Json;
        Assert.Equal(6, report.GetProperty("requests").GetInt64());
        Assert.Equal(2, report.GetProperty("unknownUsageRequests").GetInt64());
        Assert.Equal(1_621_000, report.GetProperty("totals").GetProperty("inputTokens").GetInt64());
        Assert.Equal(1157, report.GetProperty("totals").GetProperty("outputTokens").GetInt64());
        Assert.Equal(100_600, report.GetProperty("totals").GetProperty("cachedTokens").GetInt64());
        Assert.Equal(6, Assert.Single(report.GetProperty("models").EnumerateArray()).GetProperty("requests").GetInt64());
        var tiers = report.GetProperty("serviceTiers").EnumerateArray().ToArray();
        Assert.Equal(4, tiers.Length);
        Assert.Equal(5, tiers.Sum(t => t.GetProperty("requests").GetInt64()));
        Assert.All(tiers, row => Assert.Equal(Model, row.GetProperty("model").GetString()));
        var normal = Assert.Single(tiers, row => row.GetProperty("requestedTier").GetString() == "normal");
        Assert.True(normal.GetProperty("hasOrdinaryRate").GetBoolean());
        Assert.Equal(1000, normal.GetProperty("unpriced").GetProperty("inputTokens").GetInt64());
        Assert.Equal(1, normal.GetProperty("unknownUsageRequests").GetInt64());
        Assert.Contains(tiers, t => t.GetProperty("requestedTier").GetString() == "priority" &&
            t.TryGetProperty("reportedTier", out var value) && value.GetString() == "default" &&
            !t.GetProperty("hasOrdinaryRate").GetBoolean());
        var missing = Assert.Single(tiers, t => !t.TryGetProperty("reportedTier", out _));
        Assert.Equal(1, missing.GetProperty("unknownUsageRequests").GetInt64());
        var estimate = report.GetProperty("estimate");
        Assert.True(estimate.GetProperty("isPartial").GetBoolean());
        Assert.Equal(1.10024m, estimate.GetProperty("amountUsd").GetDecimal());
        Assert.Equal(1_021_000, estimate.GetProperty("unpriced").GetProperty("inputTokens").GetInt64());
        Assert.Equal(600, estimate.GetProperty("unpriced").GetProperty("cachedTokens").GetInt64());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task TextSeparatesRequestAndReportAndAppliesLimitsOnlyToDisplayedRows()
    {
        using var f = new CliFixture();
        using var store = Seed(f);
        await File.WriteAllTextAsync(UsagePricing.FilePath(f.Profile), Prices, f.Token);
        string text = (await f.Ok("usage")).Out;
        Assert.Contains("Service tiers (included above)", text);
        Assert.Contains("requested normal  reported default  2 requests  1 with unknown usage", text);
        Assert.Contains("requested priority  reported default", text);
        Assert.Contains("requested priority  reported priority", text);
        Assert.Contains("requested priority  no tier reported  1 request  1 with unknown usage", text);
        Assert.Contains($"unpriced {1000:N0} in  7 out  500 cached", text);
        Assert.Contains("~$1.10 (partial)", text);
        Assert.Contains("Actual charges can differ.", text);
        string limited = (await f.Ok("usage", "--limit", "1")).Out;
        Assert.Contains("6 requests", limited);
        Assert.Contains("Showing 1 of 4 tier groups.", limited);
        Assert.DoesNotContain("requested priority", limited);
    }

    [Fact]
    public async Task SessionUsageStaysPrivateAndNeverCombinesOtherConversations()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chosen = host.CreateChat("Current chat");
        host.Store.AddTierUsage(chosen.Id, Model, new TokenUsage(160, 10) { Tier = new("fast", "unknown") });
        host.Store.AddTierUsage(host.CreateChat("Other chat").Id, "another-model", new TokenUsage(100, 8)
        {
            Tier = new("ultrafast", "scale")
        });
        var result = await f.RunWith("/usage\n/quit\n", true, "chat", "--resume", chosen.Id);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains($"Session {chosen.Id}", result.Out);
        Assert.Contains("requested fast  reported unknown", result.Out);
        Assert.Contains("160 in  10 out  0 cached  •  unpriced", result.Out);
        Assert.DoesNotContain("another-model", result.Out);
        Assert.DoesNotContain("ultrafast", result.Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task MissingTierIsNotAnOrdinaryRateOrAnAssertionOfZeroCost()
    {
        using var f = new CliFixture();
        using var store = new SessionStore(f.Profile.SessionsPath, f.Profile.Name);
        var id = store.Create().Id;
        var instant = new DateTimeOffset(2025, 5, 1, 23, 45, 0, TimeSpan.Zero);
        store.AddTierUsage(id, Model, new TokenUsage(800, 42) { Tier = new("normal", null) }, instant);
        store.AddTierUsage(id, Model, new TokenUsage(60, 7) { Tier = new("normal", "standard") }, instant.AddHours(1));
        await File.WriteAllTextAsync(UsagePricing.FilePath(f.Profile), Prices, f.Token);
        string exact = (await f.Ok("usage", "--through", "2025-05-01")).Out;
        Assert.Contains("requested normal  no tier reported", exact);
        Assert.DoesNotContain("reported standard", exact);
        Assert.Contains("Estimated cost  Unpriced", exact);
        Assert.DoesNotContain("$0.00", exact);
        var report = (await f.Ok("usage", "--from", "2025-05-02", "--json")).Json;
        Assert.Equal(1, report.GetProperty("requests").GetInt64());
        Assert.Equal("standard", Assert.Single(report.GetProperty("serviceTiers").EnumerateArray()).GetProperty("reportedTier").GetString());
    }

    [Fact]
    public async Task NoRateCardOrInvalidPricesStillShowTierCounts()
    {
        using var f = new CliFixture();
        using var store = Seed(f);
        var noCard = (await f.Ok("usage", "--json")).Json;
        Assert.False(noCard.TryGetProperty("estimate", out _));
        Assert.Equal(4, noCard.GetProperty("serviceTiers").GetArrayLength());
        await File.WriteAllTextAsync(UsagePricing.FilePath(f.Profile), "broken", f.Token);
        var broken = (await f.Ok("usage", "--json")).Json;
        Assert.True(broken.TryGetProperty("pricingError", out _));
        Assert.Equal(4, broken.GetProperty("serviceTiers").GetArrayLength());
    }

    [Fact]
    public async Task IncompleteCallWithoutCountersDoesNotLookLikeAZeroTokenCharge()
    {
        using var f = new CliFixture();
        using var store = new SessionStore(f.Profile.SessionsPath, f.Profile.Name);
        var id = store.Create().Id;
        store.AddUsage(id, 500_000, 0, Model);
        store.AddTierUsage(id, Model, new TokenUsage(0, 0) { Tier = new("priority", null, UnknownUsage: true) });
        await File.WriteAllTextAsync(UsagePricing.FilePath(f.Profile), Prices, f.Token);
        string text = (await f.Ok("usage")).Out;
        Assert.Contains("~$1.00 (partial)", text);
        Assert.Contains("1 with unknown usage", text);
        Assert.DoesNotContain("Unpriced  0 in", text);
    }

    [Fact]
    public async Task ACorruptPresetHidesLabelsWithoutDroppingTierOrModelTotals()
    {
        using var f = new CliFixture();
        using var store = Seed(f);
        await File.WriteAllTextAsync(Path.Combine(f.Profile.Home, "moa.json"), "private-corrupt-content", f.Token);
        var report = await f.Ok("usage", "--json");
        Assert.Equal(6, report.Json.GetProperty("requests").GetInt64());
        Assert.Contains("Model withheld", report.Out);
        Assert.DoesNotContain(Model, report.Out);
        Assert.DoesNotContain("private-corrupt-content", report.Out + report.Error);
    }

    [Fact]
    public async Task ModelAndSessionProjectionsNeverEchoPathsOrApiKeysEvenInEstimates()
    {
        using var f = new CliFixture();
        const string sentinel = "synthetic-billing-key";
        string variable = "HERMES_CLI_USAGE_" + Guid.NewGuid().ToString("N");
        f.Profile.Save(f.Profile.Load() with { KeyVariable = variable });
        Environment.SetEnvironmentVariable(variable, sentinel);
        try
        {
            using var store = new SessionStore(f.Profile.SessionsPath, f.Profile.Name);
            var id = store.Create("Inspect /private/project/models").Id;
            foreach (var name in new[] { sentinel, "https://invalid.example/provider?key=x", "/private/machine.gguf", @"C:\Private\demo.gguf", "model\u202Ehidden" })
                store.AddTierUsage(id, name, new TokenUsage(12, 8) { Tier = new("priority", "default") });
            await File.WriteAllTextAsync(UsagePricing.FilePath(f.Profile), Prices, f.Token);
            foreach (var result in new[] { await f.Ok("usage"), await f.Ok("usage", "--json") })
            {
                string visible = result.Out + result.Error;
                Assert.Contains("Model withheld", visible);
                Assert.Contains("Title withheld", visible);
                Assert.DoesNotContain("private/", visible);
                Assert.DoesNotContain("invalid.example", visible);
                Assert.DoesNotContain("demo.gguf", visible);
                Assert.DoesNotContain("hidden", visible);
                Assert.DoesNotContain(sentinel, visible);
            }
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Fact]
    public void LabelMaskLeavesVendorIdsAndPunctuationButRejectsPathLikeValues()
    {
        var labels = new UsageLabels(value => value);
        Assert.Equal(Model, labels.Model(Model));
        Assert.Equal("Model withheld", labels.Model("~/models/example.gguf"));
        Assert.Equal("Model withheld", labels.Model("../models/example.gguf"));
        Assert.Equal("Model withheld", labels.Model("data/models/example.gguf"));
        Assert.Equal("Model withheld", labels.Model("file:///data/example.gguf"));
        Assert.Equal("Title withheld", labels.Title("Summarize @file:notes.md"));
        Assert.Equal("Title withheld", labels.Title("Build C:\\Project"));
        Assert.Equal("Title withheld", labels.Title("Inspect ../sample"));
        Assert.Equal("Title withheld", labels.Title("Inspect dir=/private/project"));
        Assert.Equal("Model withheld", new UsageLabels(null).Model(Model));
    }
}

public sealed partial class TerminalMixtureTests
{
    [Fact]
    public async Task MixtureAndFastUnknownRequestsAppearOnceInTheSameUsageReport()
    {
        using var f = new CliFixture();
        Configure(f);
        var request = await new Probe(f).Run("/moa compare\ny\ny\n/quit\n");
        Assert.Contains("The final answer.", request.Out);
        using var store = new SessionStore(f.Profile.SessionsPath, f.Profile.Name);
        var id = Assert.Single(store.List()).Id;
        store.AddTierUsage(id, "advisor-a", new TokenUsage(0, 0) { Tier = new("priority", null, UnknownUsage: true) });
        store.AddTierUsage(id, "advisor-a", new TokenUsage(800, 140, 400) { Tier = new("priority", "priority") });
        var report = (await f.Ok("usage", "--json")).Json;
        Assert.Equal(5, report.GetProperty("requests").GetInt64());
        Assert.Equal(2, report.GetProperty("unknownUsageRequests").GetInt64());
        Assert.Equal(840, report.GetProperty("totals").GetProperty("inputTokens").GetInt64());
        Assert.Equal(1, report.GetProperty("mixtureRoutes").EnumerateArray().Sum(r => r.GetProperty("unknownUsageRequests").GetInt32()));
        Assert.Equal(1, report.GetProperty("serviceTiers").EnumerateArray().Sum(r => r.GetProperty("unknownUsageRequests").GetInt32()));
        var text = (await f.Ok("usage")).Out;
        Assert.Contains("Mixture routes (included above)", text);
        Assert.Contains("Service tiers (included above)", text);
        Assert.DoesNotContain("private/v1", text);
    }
}
