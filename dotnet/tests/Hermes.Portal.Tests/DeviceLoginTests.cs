using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using static Hermes.Portal.Tests.Fixture;

namespace Hermes.Portal.Tests;

public sealed class DeviceLoginTests
{
    [Fact]
    public async Task LoginShowsOnlyThePublicCodeBeforePollingAndKeepsCredentialsOffThePublicClient()
    {
        var clock = new ManualClock();
        var auth = Login();
        var models = Models();
        using var portal = new NousPortal(auth, models, clock);
        PortalVerification? shown = null;
        await portal.SignInAsync(code =>
        {
            Assert.Single(auth.Requests);
            Assert.False(portal.IsSignedIn);
            shown = code;
        }, Token);

        Assert.NotNull(shown);
        Assert.Equal(PublicCode, shown.UserCode);
        Assert.Equal(VerifyUrl, shown.VerificationUri.AbsoluteUri);
        Assert.Equal(Complete, shown.VerificationUriComplete.AbsoluteUri);
        Assert.Equal(clock.GetUtcNow().AddMinutes(10), shown.ExpiresAt);
        Assert.DoesNotContain(PrivateCode, JsonSerializer.Serialize(shown));
        Assert.DoesNotContain(PublicCode, shown.ToString());
        Assert.True(portal.IsSignedIn);
        Assert.Equal(clock.GetUtcNow().AddMinutes(15), portal.ExpiresAt);
        Assert.Collection(auth.Requests, device =>
        {
            Assert.Equal(DeviceUrl, device.Url);
            Assert.Equal("POST", device.Method);
            Assert.Equal(2, device.Fields.Count);
            Assert.Equal("hermes-cli", device.Fields["client_id"]);
            Assert.Equal(Invoke, device.Fields["scope"]);
        }, exchange =>
        {
            Assert.Equal(TokenUrl, exchange.Url);
            Assert.Equal("POST", exchange.Method);
            Assert.Equal(3, exchange.Fields.Count);
            Assert.Equal("hermes-cli", exchange.Fields["client_id"]);
            Assert.Equal("urn:ietf:params:oauth:grant-type:device_code", exchange.Fields["grant_type"]);
            Assert.Equal(PrivateCode, exchange.Fields["device_code"]);
        });
        Assert.All(auth.Requests, call =>
        {
            Assert.Null(call.Authorization);
            Assert.Null(call.RefreshHeader);
        });
        using var response = await portal.InferenceClient.GetAsync("models", Token);
        var sent = Assert.Single(models.Requests);
        Assert.Equal("Bearer " + Access, sent.Authorization);
        Assert.Equal("https://inference-api.nousresearch.com/v1/models", sent.Url);
        Assert.Null(sent.RefreshHeader);
        Assert.Null(response.RequestMessage!.Headers.Authorization);
        Assert.Null(portal.InferenceClient.DefaultRequestHeaders.Authorization);
        var published = JsonSerializer.Serialize(portal);
        Assert.DoesNotContain(Refresh, published);
        Assert.DoesNotContain(Access, published);
        portal.SignOut();
        Assert.False(portal.IsSignedIn);
        Assert.Null(portal.ExpiresAt);
        var error = await Assert.ThrowsAsync<PortalException>(() => portal.InferenceClient.GetAsync("models", Token));
        Assert.True(error.RequiresSignIn);
        Assert.Single(models.Requests);
    }

    [Fact]
    public async Task PollingHonorsSlowDownAndBoundedEdgeBackoff()
    {
        var clock = new ManualClock();
        var auth = new Handler((number, _, _) =>
        {
            var reply = number switch
            {
                1 => Device(),
                2 or 4 => Error("authorization_pending"),
                3 => Error("slow_down", HttpStatusCode.TooManyRequests),
                5 => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
                6 => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("<html>challenge</html>") },
                7 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                _ => Grant()
            };
            if (number == 5) reply.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(11));
            if (number == 6) reply.Headers.Add("x-vercel-mitigated", "challenge");
            if (number == 7) reply.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(10));
            return Task.FromResult(reply);
        });
        using var portal = new NousPortal(auth, Models(), clock);
        var login = portal.SignInAsync(_ => { }, Token);
        var calls = 2;
        foreach (var seconds in new[] { 1, 6, 6, 11, 22, 60 })
        {
            await clock.WaitForDelayAsync(seconds);
            Assert.Equal(calls, auth.Requests.Count);
            clock.Advance(seconds - 1);
            Assert.Equal(calls++, auth.Requests.Count);
            clock.Advance(1);
        }
        await login.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(8, auth.Requests.Count);
        Assert.True(portal.IsSignedIn);
    }

    [Theory]
    [InlineData(true, "temporarily_unavailable")]
    [InlineData(false, "expired_token")]
    public async Task DeviceDeadlineStopsPollingDuringBackoff(bool unavailable, string code)
    {
        var clock = new ManualClock();
        var auth = new Handler((number, _, _) => Task.FromResult(number == 1 ? Device(4) :
            unavailable ? new HttpResponseMessage(HttpStatusCode.BadGateway) : Error("slow_down")));
        using var portal = new NousPortal(auth, Models(), clock);
        var login = portal.SignInAsync(_ => { }, Token);
        await clock.WaitForDelayAsync(unavailable ? 5 : 6);
        clock.Advance(4);
        var error = await Assert.ThrowsAsync<PortalException>(() => login.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.Equal(code, error.Code);
        Assert.False(portal.IsSignedIn);
        Assert.Equal(2, auth.Requests.Count);
    }

    [Fact]
    public async Task CancellationWhileWaitingNeverExchangesTheCodeAgain()
    {
        var clock = new ManualClock();
        var auth = new Handler((n, _, _) => Task.FromResult(n == 1 ? Device() : Error("authorization_pending")));
        using var portal = new NousPortal(auth, Models(), clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var login = portal.SignInAsync(_ => { }, stop.Token);
        await clock.WaitForDelayAsync(1);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login);
        clock.Advance(800);
        Assert.Equal(2, auth.Requests.Count);
        Assert.False(portal.IsSignedIn);
    }

    [Fact]
    public async Task NewLoginSupersedesAnOlderResponseEvenWhenTheHandlerIgnoresCancellation()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auth = new Handler((number, _, _) => number == 2 ? pending.Task :
            Task.FromResult(number == 4 ? Grant(Rotated, Next) : Device()));
        var models = Models();
        using var portal = new NousPortal(auth, models);
        var original = portal.SignInAsync(_ => { }, Token);
        await portal.SignInAsync(_ => { }, Token);
        pending.SetResult(Grant());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => original);
        using var result = await portal.InferenceClient.GetAsync("models", Token);
        Assert.Equal("Bearer " + Rotated, Assert.Single(models.Requests).Authorization);
    }

    [Theory]
    [InlineData("access_denied", "access_denied")]
    [InlineData("expired_token", "expired_token")]
    [InlineData(Refresh, "authorization_failed")]
    public async Task DeclinedOrInvalidDeviceCodeDoesNotEchoTheServerError(string serverError, string expected)
    {
        var auth = new Handler((number, _, _) => Task.FromResult(number == 1 ? Device() : Error(serverError)));
        using var portal = new NousPortal(auth, Models());
        var error = await Assert.ThrowsAsync<PortalException>(() => portal.SignInAsync(_ => { }, Token));
        Assert.Equal(expected, error.Code);
        Safe(error);
        Assert.False(portal.IsSignedIn);
    }

    [Theory]
    [InlineData("http://portal.nousresearch.com/device?user_code=TEXT-1234")]
    [InlineData("https://portal.nousresearch.com.untrusted.invalid/device?user_code=TEXT-1234")]
    [InlineData("https://portal.nousresearch.com@untrusted.invalid/device?user_code=TEXT-1234")]
    [InlineData("https://portal.nousresearch.com:555/device?user_code=TEXT-1234")]
    [InlineData("https://portal.nousresearch.com/device?user_code=DIFFERENT")]
    [InlineData(Complete + "&return=https://untrusted.invalid")]
    [InlineData(Complete + "#unexpected")]
    public async Task UntrustedVerificationLinksNeverReachTheUiOrTheTokenEndpoint(string url)
    {
        var auth = new Handler((_, _, _) => Task.FromResult(Device(url: url)));
        using var portal = new NousPortal(auth, Models());
        var called = false;
        var error = await Assert.ThrowsAsync<PortalException>(() => portal.SignInAsync(_ => called = true, Token));
        Assert.Equal("invalid_device_response", error.Code);
        Assert.False(called);
        Assert.Single(auth.Requests);
        Safe(error);
    }

    [Fact]
    public async Task RedirectsAreRejectedWithoutFollowingLocation()
    {
        var auth = new Handler((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
        {
            Headers = { Location = new Uri("https://untrusted.invalid/" + Refresh) }
        }));
        using var portal = new NousPortal(auth, Models());
        var error = await Assert.ThrowsAsync<PortalException>(() => portal.SignInAsync(_ => { }, Token));
        Assert.Equal("unexpected_redirect", error.Code);
        Assert.Single(auth.Requests);
        Safe(error);
    }
}
