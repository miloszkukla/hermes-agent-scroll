using Hermes.Application;
using Hermes.Storage;

namespace Hermes.Cli.Tests;

public sealed class UsagePriceTests
{
    [Fact]
    public async Task UsageShowsEstimatesAlongsideUnpricedTokensWithoutChangingCounters()
    {
        using var f = new CliFixture();
        using var store = new SessionStore(f.Profile.SessionsPath, f.Profile.Name);
        var session = store.Create();
        store.AddUsage(session.Id, 1_000_000, 40, "test-model", 20);
        Assert.False((await f.Ok("usage", "--json")).Json.TryGetProperty("estimate", out _));
        var path = UsagePricing.FilePath(f.Profile);
        await File.WriteAllTextAsync(path, """{"models":{"test-model":{"input":2,"cache_read":1}}}""", f.Token);
        var result = (await f.Ok("usage", "--json")).Json;
        var estimate = result.GetProperty("estimate");
        Assert.True(estimate.GetProperty("isPartial").GetBoolean());
        Assert.Equal(1.99998m, estimate.GetProperty("amountUsd").GetDecimal());
        Assert.Equal(40, estimate.GetProperty("unpriced").GetProperty("outputTokens").GetInt64());
        Assert.Equal(40, result.GetProperty("totals").GetProperty("outputTokens").GetInt64());
        Assert.Contains("~$2.00 (partial)", (await f.Ok("usage")).Out);
        await File.WriteAllTextAsync(path, "not a rate card", f.Token);
        var malformed = (await f.Ok("usage", "--json")).Json;
        Assert.False(malformed.TryGetProperty("estimate", out _));
        Assert.Contains("pricing.json", malformed.GetProperty("pricingError").GetString());
        Assert.Equal(1_000_000, malformed.GetProperty("totals").GetProperty("inputTokens").GetInt64());
    }
}
