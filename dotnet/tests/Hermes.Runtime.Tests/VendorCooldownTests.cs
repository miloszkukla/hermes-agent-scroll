using System.Globalization;
using System.Net;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed partial class ProviderCooldownTests
{
    private const string ResetAt = "x-ratelimit-reset";
    private const string Requests = "x-ratelimit-reset-requests";
    private const string Tokens = "x-ratelimit-reset-tokens";
    private const string MessageRequests = "anthropic-ratelimit-requests-reset";
    private const string MessageTokens = "anthropic-ratelimit-tokens-reset";

    private static HttpResponseMessage WithHeader(HttpResponseMessage response, string name, string value)
    {
        Assert.True(response.Headers.TryAddWithoutValidation(name, value));
        return response;
    }

    [Theory]
    [InlineData(Requests, "6m0s", "6 minutes")]
    [InlineData(Tokens, "1h2m3s", "2 hours")]
    [InlineData(MessageRequests, "45s", "45 seconds")]
    [InlineData(MessageTokens, "25", "25 seconds")]
    [InlineData(Requests, "5100ms", "6 seconds")]
    [InlineData(Tokens, "5s500ms", "6 seconds")]
    [InlineData(Requests, "6.25S", "7 seconds")]
    [InlineData(Requests, "9999999999999999999999999999h", "extended wait")]
    public async Task VendorBucketWindowsPreventEarlyRetries(string name, string raw, string hint)
    {
        Assert.Contains(hint, await Rejected(WithHeader(Limit(), name, raw)));
    }

    [Fact]
    public async Task VendorAbsoluteDeadlinesUseTheNamedClockAndIgnoreExpiredInstants()
    {
        var future = DateTimeOffset.UtcNow.AddSeconds(50);
        foreach (var raw in new[] { future.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            future.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture), future.ToString("O") })
        {
            var response = WithHeader(WithHeader(Limit(), ResetAt, raw), Requests, "4m");
            Assert.Contains("seconds", await Rejected(response));
        }
        foreach (var name in new[] { MessageRequests, MessageTokens })
        {
            Assert.Contains("seconds", await Rejected(WithHeader(Limit(), name, future.ToString("O"))));
            var past = WithHeader(Limit(), name, "2020-02-01T04:05:06Z");
            Assert.DoesNotContain("suggests waiting", await Rejected(past, retries: false));
        }
        var expired = WithHeader(WithHeader(Limit(), ResetAt, "1600000000"), MessageTokens, "6m0s");
        Assert.Contains("6 minutes", await Rejected(expired));
    }

    [Fact]
    public async Task ExplicitHintsTakePrecedenceOverVendorBucketWindows()
    {
        var response = WithHeader(WithHeader(Limit(), Tokens, "3m"), Requests, "7m");
        Assert.Contains("7 minutes", await Rejected(response));
        Assert.Contains("16 seconds", await Rejected(WithHeader(Limit("16"), Tokens, "7m")));
        Assert.Contains("12 seconds", await Rejected(WithHeader(Limit(json: """{"retry_after":12}"""), Tokens, "7m")));
        Assert.Contains("1 second", await Rejected(WithHeader(Limit(), Requests, "20ms"), retries: false));
    }

    [Theory]
    [InlineData("  ")]
    [InlineData("1h1h")]
    [InlineData("1m2h")]
    [InlineData("6m 0s")]
    [InlineData("1.2.3s")]
    [InlineData("20ms!")]
    [InlineData("-5s")]
    [InlineData("1, 60")]
    [InlineData("2030-13-40T00:00:00Z")]
    [InlineData(Secret)]
    public async Task InvalidAndAmbiguousBucketHintsAreNeverCopiedOrReplayed(string value)
    {
        Assert.DoesNotContain("suggests waiting", await Rejected(WithHeader(Limit(), Requests, value)));
    }

    [Fact]
    public async Task DuplicateBucketHeadersAndConflictingFallbacksCannotReEnableRetry()
    {
        await Rejected(WithHeader(WithHeader(Limit(), Requests, "1"), Requests, "90"));
        await Rejected(WithHeader(Limit(Secret), MessageTokens, "1s"));
    }

    [Theory]
    [InlineData(Limited, "false")]
    [InlineData(Busy, " FALSE ")]
    [InlineData(HttpStatusCode.BadGateway, "false")]
    [InlineData(HttpStatusCode.GatewayTimeout, "false")]
    [InlineData(HttpStatusCode.BadRequest, "false")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "false")]
    [InlineData(Busy, "true, false")]
    [InlineData(Busy, Secret)]
    public async Task ProviderVetoAlsoStopsCompatibilityAndFallback(HttpStatusCode status, string flag)
    {
        using var wire = new ProviderFixture();
        var response = Limit("0.01", json: """{"error":{"message":"unsupported stream_options"}}""", status: status);
        wire.Add(WithHeader(response, "X-Should-Retry", flag));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            NoSwitch(Client(wire, true)).CompleteAsync(Prompt, Tools, _ => { }, cancellationToken: Token));
        Assert.Equal(status, error.StatusCode);
        Assert.DoesNotContain(Secret, error.ToString());
        Assert.Contains("Check for queued work or completed actions", error.Message);
        Assert.Single(wire.Requests);
    }

    [Fact]
    public async Task APositiveRetryFlagCanNeverGrantPermission()
    {
        const string flag = "x-should-retry";
        await Rejected(WithHeader(Limit("0.01"), flag, "true"), retries: false);
        await Rejected(WithHeader(Limit("15"), flag, "true"));
        await Rejected(WithHeader(Limit("0.01", status: HttpStatusCode.PaymentRequired), flag, "true"));
        await Rejected(WithHeader(WithHeader(Limit("0.01"), flag, "true"), flag, "false"));
        using var wire = new ProviderFixture();
        wire.Add(WithHeader(Limit("0.01"), flag, "true"));
        wire.AddJson(Reply(Chat));
        var reply = await Client(wire, true).CompleteAsync(Prompt, Tools, _ => { }, cancellationToken: Token);
        Assert.Equal("All done", reply.Content);
        Assert.Equal(2, wire.Requests.Count);
    }
}
