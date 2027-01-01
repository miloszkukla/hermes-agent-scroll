using System.Net;
using System.Text;
using System.Text.Json;
using static Hermes.Portal.Tests.Fixture;

namespace Hermes.Portal.Tests;

public sealed class BillingTests
{
    private const string State = "https://portal.nousresearch.com/api/billing/state";
    private const string Plan = "https://portal.nousresearch.com/api/billing/subscription";
    private const string Identity = "user-private@untrusted.invalid";

    private static Handler Account(Func<HttpResponseMessage> read) =>
        new((n, _, _) => Task.FromResult(n switch { 1 => Device(), 2 => Grant(), _ => read() }));

    private static void ReadOnly(Handler auth, string url)
    {
        var calls = auth.Requests.ToArray();
        Assert.Equal(3, calls.Length);
        Assert.Equal(Invoke, calls[0].Fields["scope"]);
        Assert.Equal(TokenUrl, calls[1].Url);
        Assert.Equal(new Captured("GET", url, "Bearer " + Access, null, ""), calls[2]);
    }

    [Fact]
    public async Task BalanceUsesOnePinnedReadAndDropsAllIdentitiesAndPaymentMethods()
    {
        var auth = Account(() => Reply(new
        {
            org = new { id = Identity, name = Identity, role = Identity },
            balanceUsd = "1234.56", card = new { last4 = "7391", brand = Identity },
            paymentMethod = new { email = Identity, paymentMethodId = Refresh },
            portalUrl = "https://untrusted.invalid/?" + PrivateCode, cliBillingEnabled = true,
            monthlyCap = new { limitUsd = "2000", spentThisMonthUsd = 0, isDefaultCeiling = true },
            autoReload = new { enabled = true, thresholdUsd = "0.001", reloadToUsd = 30.5m, card = Identity },
            keepGoingOnCredits = new { enabled = false }
        }));
        var inference = Models();
        using var portal = new NousPortal(auth, inference);
        await portal.SignInAsync(_ => { }, Token);
        var result = await portal.GetBillingOverviewAsync(Token);
        ReadOnly(auth, State);
        Assert.Empty(inference.Requests);
        Assert.True(result.IsCurrent);
        Assert.Equal(1234.56m, result.BalanceUsd);
        Assert.Equal(2000m, result.MonthlyLimitUsd);
        Assert.True(result.DefaultCeiling);
        Assert.Equal(0m, result.SpentThisMonthUsd);
        Assert.True(result.AutoReload);
        Assert.Equal(0.001m, result.ReloadThresholdUsd);
        Assert.Equal(30.5m, result.ReloadToUsd);
        Assert.False(result.KeepGoingOnCredits);
        Assert.Equal(5, result.Rows.Count);
        Assert.Contains("Balance • $1234.56", result.Details);
        Assert.Contains("$2000 (default ceiling)", result.Details);
        Assert.Contains("Spent this month • $0", result.Details);
        Assert.Contains("threshold $0.001, target $30.50", result.Details);
        Assert.Contains("Keep going on credits • off", result.Details);
        var visible = JsonSerializer.Serialize(result) + result;
        foreach (var secret in new[] { "untrusted.invalid", "7391", PrivateCode, Access, Refresh })
            Assert.DoesNotContain(secret, visible);
        Assert.DoesNotContain("1234.56", result.ToString());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"balanceUsd":false,"autoReload":{"enabled":"false"},"monthlyCap":{"limitUsd":-1}}""")]
    [InlineData("""{"balanceUsd":"1e-250","keepGoingOnCredits":false,"monthlyCap":{"spentThisMonthUsd":true}}""")]
    [InlineData("""{"balanceUsd":"NaN","autoReload":[],"monthlyCap":null,"keepGoingOnCredits":{"enabled":0}}""")]
    [InlineData("""{"balanceUsd":"0.00000000000000000000000000001","autoReload":{"thresholdUsd":{}}}""")]
    [InlineData("""{"balanceUsd":"$0","autoReload":{"enabled":1},"monthlyCap":{"isDefaultCeiling":"yes"}}""")]
    public async Task MissingAndMalformedCannotBecomeZeroOrDisabled(string json)
    {
        using var portal = new NousPortal(Account(() => new() { Content = new StringContent(json) }), Models());
        await portal.SignInAsync(_ => { }, Token);
        var result = await portal.GetBillingOverviewAsync(Token);
        Assert.Null(result.BalanceUsd);
        Assert.Null(result.MonthlyLimitUsd);
        Assert.Null(result.DefaultCeiling);
        Assert.Null(result.SpentThisMonthUsd);
        Assert.Null(result.KeepGoingOnCredits);
        Assert.Null(result.AutoReload);
        Assert.All(result.Rows, row => Assert.Equal("unavailable", row.Value));
    }

    [Theory]
    [InlineData("free", "Free")]
    [InlineData("Plus", "Plus")]
    [InlineData("SUPER", "Super")]
    [InlineData("Ultra", "Ultra")]
    [InlineData(Identity, "unavailable")]
    [InlineData("Free\ncharged!", "unavailable")]
    public async Task PlanReadIncludesOnlyFixedLabelsNumbersAndDates(string name, string expected)
    {
        var auth = Account(() => Reply(new
        {
            org = new { id = Identity }, tiers = new[] { new { name = Identity } },
            current = new
            {
                tierId = Identity, tierName = name, monthlyCredits = "0", creditsRemaining = 1.25m,
                cycleEndsAt = "2026-07-01T10:23:00-03:00", cancelAtPeriodEnd = false,
                pendingDowngradeTierName = Identity, pendingDowngradeAt = "2026-07-01"
            }
        }));
        using var portal = new NousPortal(auth, Models());
        await portal.SignInAsync(_ => { }, Token);
        var result = await portal.GetBillingPlanAsync(Token);
        ReadOnly(auth, Plan);
        Assert.True(result.IsCurrent);
        Assert.Equal(("Current plan", expected), result.Rows[0]);
        Assert.Contains(("Monthly credits", "0"), result.Rows);
        Assert.Contains(("Credits remaining", "1.25"), result.Rows);
        Assert.Contains(("Cycle ends", "2026-07-01 10:23 -03:00"), result.Rows);
        Assert.Contains(("Downgrade date", "2026-07-01"), result.Rows);
        Assert.Contains(("Scheduled downgrade", "unavailable"), result.Rows);
        Assert.DoesNotContain(Identity, result.Details + result + JsonSerializer.Serialize(result));
        Assert.DoesNotContain("charged!", result.Details);
    }

    [Theory]
    [InlineData("""{"current":null}""", "No current subscription")]
    [InlineData("{}", "unavailable")]
    [InlineData("""{"current":{"name":"Ultra","monthlyCredits":0}}""", "unavailable")]
    [InlineData("""{"current":false}""", "unavailable")]
    public async Task OnlyAnExplicitNullDenotesNoPlan(string json, string expected)
    {
        using var portal = new NousPortal(Account(() => new() { Content = new StringContent(json) }), Models());
        await portal.SignInAsync(_ => { }, Token);
        var result = await portal.GetBillingPlanAsync(Token);
        Assert.Equal(("Current plan", expected), Assert.Single(result.Rows));
    }

    [Fact]
    public async Task CancellationTakesPrecedenceAndUnknownDatesAreNotEchoed()
    {
        using var portal = new NousPortal(Account(() => Reply(new
        {
            current = new
            {
                id = "opaque", name = "Plus", cycleEndsAt = "2026-02-30", cancelAtPeriodEnd = true,
                cancellationEffectiveAt = Identity, pendingDowngradeTierName = "Free"
            }
        })), Models());
        await portal.SignInAsync(_ => { }, Token);
        var result = await portal.GetBillingPlanAsync(Token);
        Assert.Contains(("Current plan", "Plus"), result.Rows);
        Assert.Contains(("Cancellation at period end", "yes"), result.Rows);
        Assert.Contains(("Cancellation effective", "unavailable"), result.Rows);
        Assert.Contains(("Cycle ends", "unavailable"), result.Rows);
        Assert.DoesNotContain("downgrade", result.Details);
        Assert.DoesNotContain(Identity, result.Details);
    }

    [Theory]
    [InlineData(200, "billing_unavailable")]
    [InlineData(302, "billing_unavailable")]
    [InlineData(401, "billing_unauthorized")]
    [InlineData(403, "billing_forbidden")]
    [InlineData(429, "billing_unavailable")]
    [InlineData(500, "billing_unavailable")]
    public async Task RefusalNeverFollowsRedirectsChangesGrantsOrRetries(int code, string reason)
    {
        var auth = Account(() =>
        {
            var response = Error("insufficient_scope", (HttpStatusCode)code);
            response.Headers.Location = new Uri("https://untrusted.invalid/?code=" + Refresh);
            return response;
        });
        using var portal = new NousPortal(auth, Models());
        await portal.SignInAsync(_ => { }, Token);
        var error = await Assert.ThrowsAsync<PortalException>(() => portal.GetBillingOverviewAsync(Token));
        Assert.Equal(reason, error.Code);
        Safe(error);
        Assert.True(portal.IsSignedIn);
        ReadOnly(auth, State);
    }

    [Theory]
    [InlineData("transport")]
    [InlineData("array")]
    [InlineData("html")]
    [InlineData("duplicate")]
    [InlineData("surrogate")]
    [InlineData("oversized")]
    public async Task UntrustedDataAndTransportFailuresNeverEscape(string mode)
    {
        var auth = Account(() =>
        {
            string json = mode switch
            {
                "transport" => throw new HttpRequestException(Access + Refresh + Identity),
                "array" => "[]",
                "html" => "<html>" + Identity,
                "duplicate" => """{"current":null,"current":{"name":"Free"}}""",
                "surrogate" => """{"current":{"tierId":"\ud800"}}""",
                _ => JsonSerializer.Serialize(new { current = (object?)null, junk = new string('x', 65536) })
            };
            var response = new HttpResponseMessage { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            response.Content.Headers.ContentLength = null;
            return response;
        });
        using var portal = new NousPortal(auth, Models());
        await portal.SignInAsync(_ => { }, Token);
        var error = await Assert.ThrowsAsync<PortalException>(() => portal.GetBillingPlanAsync(Token));
        Safe(error);
        Assert.Null(error.InnerException);
        ReadOnly(auth, Plan);
    }
}
