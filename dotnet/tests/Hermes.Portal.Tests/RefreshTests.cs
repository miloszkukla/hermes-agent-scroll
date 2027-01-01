using System.Net;
using static Hermes.Portal.Tests.Fixture;

namespace Hermes.Portal.Tests;

public sealed class RefreshTests
{
    [Fact]
    public async Task SimultaneousCallsShareOneRotationEvenWhenTheFirstWaiterCancels()
    {
        var clock = new ManualClock();
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var auth = new Handler((number, _, _) =>
        {
            if (number == 3)
            {
                posted.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(number switch
            {
                1 => Device(),
                2 => Grant(),
                _ => Grant(Rotated, null)
            });
        });
        var models = Models();
        using var portal = new NousPortal(auth, models, clock);
        await portal.SignInAsync(_ => { }, Token);
        clock.Advance(779);
        using var before = await portal.InferenceClient.GetAsync("models", Token);
        Assert.Equal("Bearer " + Access, Assert.Single(models.Requests).Authorization);
        clock.Advance(1);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var first = portal.InferenceClient.GetAsync("models", stop.Token);
        await posted.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var requests = Enumerable.Range(0, 8).Select(_ => portal.InferenceClient.GetAsync("models", Token)).ToArray();
        var explicitRefresh = portal.RefreshAsync(Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(3, auth.Requests.Count);
        Assert.Single(models.Requests);
        pending.SetResult(Grant(Rotated, Next));
        foreach (var response in await Task.WhenAll(requests)) response.Dispose();
        await explicitRefresh;
        Assert.Equal(9, models.Requests.Count);
        Assert.All(models.Requests.Skip(1), sent => Assert.Equal("Bearer " + Rotated, sent.Authorization));
        Assert.Equal(clock.GetUtcNow().AddMinutes(15), portal.ExpiresAt);
        await portal.RefreshAsync(Token);
        await portal.RefreshAsync(Token);
        Assert.Equal([Refresh, Next, Next], auth.Requests.Skip(2).Select(r => r.RefreshHeader));
        foreach (var call in auth.Requests.Skip(2))
        {
            Assert.Equal("POST", call.Method);
            Assert.Equal(TokenUrl, call.Url);
            Assert.Equal(3, call.Fields.Count);
            Assert.Equal("refresh_token", call.Fields["grant_type"]);
            Assert.Equal("hermes-cli", call.Fields["client_id"]);
            Assert.Equal(Invoke, call.Fields["scope"]);
            Assert.DoesNotContain(Refresh, call.Body);
            Assert.DoesNotContain(Next, call.Body);
            Assert.Null(call.Authorization);
        }
    }

    [Fact]
    public async Task JwtLifetimeUsesIssuerClockAndInitialNearExpiryIsRefreshedBeforeUse()
    {
        var clock = new ManualClock();
        var shortLived = Jwt(new { scope = Invoke, exp = 140, iat = 20 });
        var usable = Jwt(new { scp = new[] { Invoke }, exp = 940, iat = 40 });
        var auth = new Handler((number, _, _) => Task.FromResult(number switch
        {
            1 => Device(),
            2 => Grant(shortLived),
            _ => Grant(usable, Next)
        }));
        var models = Models();
        using var portal = new NousPortal(auth, models, clock);
        await portal.SignInAsync(_ => { }, Token);
        Assert.Equal(3, auth.Requests.Count);
        Assert.Equal(clock.GetUtcNow().AddSeconds(900), portal.ExpiresAt);
        using var result = await portal.InferenceClient.GetAsync("models", Token);
        Assert.Equal("Bearer " + usable, Assert.Single(models.Requests).Authorization);
    }

    [Theory]
    [InlineData("invalid_grant")]
    [InlineData("invalid_token")]
    [InlineData("refresh_token_reused")]
    [InlineData("invalid_scope")]
    public async Task RevokedRefreshRequiresANewLogin(string code)
    {
        var auth = new Handler((n, _, _) => Task.FromResult(n switch
        {
            1 => Device(), 2 => Grant(), _ => Error(code)
        }));
        using var portal = new NousPortal(auth, Models());
        await portal.SignInAsync(_ => { }, Token);
        var error = await Assert.ThrowsAsync<PortalException>(() => portal.RefreshAsync(Token));
        Assert.True(error.RequiresSignIn);
        Assert.False(error.Retryable);
        Assert.False(portal.IsSignedIn);
        Assert.Null(portal.ExpiresAt);
        Safe(error);
        await Assert.ThrowsAsync<PortalException>(() => portal.RefreshAsync(Token));
        Assert.Equal(3, auth.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task TemporaryServiceFailureKeepsTheGrantForAnExplicitRetry(HttpStatusCode status)
    {
        var auth = new Handler((n, _, _) =>
        {
            var response = n switch
            {
                1 => Device(), 2 => Grant(), 3 => new HttpResponseMessage(status), _ => Grant(Rotated, Next)
            };
            if (status == HttpStatusCode.Forbidden && n == 3) response.Headers.Add("x-vercel-mitigated", "challenge");
            return Task.FromResult(response);
        });
        using var portal = new NousPortal(auth, Models());
        await portal.SignInAsync(_ => { }, Token);
        var problem = await Assert.ThrowsAsync<PortalException>(() => portal.RefreshAsync(Token));
        Assert.True(problem.Retryable);
        Assert.True(portal.IsSignedIn);
        await portal.RefreshAsync(Token);
        Assert.Equal([Refresh, Refresh], auth.Requests.Skip(2).Select(call => call.RefreshHeader));
    }

    [Fact]
    public async Task LostRefreshResponseNeverReplaysTheSingleUseGrant()
    {
        var auth = new Handler((n, _, _) => Task.FromResult(n switch
        {
            1 => Device(), 2 => Grant(), _ => throw new HttpRequestException(Refresh + Access)
        }));
        using var portal = new NousPortal(auth, Models());
        await portal.SignInAsync(_ => { }, Token);
        var problem = await Assert.ThrowsAsync<PortalException>(() => portal.RefreshAsync(Token));
        Assert.Equal("refresh_uncertain", problem.Code);
        Assert.True(problem.RequiresSignIn);
        Safe(problem);
        await Assert.ThrowsAsync<PortalException>(() => portal.RefreshAsync(Token));
        Assert.Equal(3, auth.Requests.Count);
    }

    [Fact]
    public async Task SignOutCancelsRotationAndSuppressesItsLateResult()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var auth = new Handler(async (number, _, token) =>
        {
            if (number < 3) return number == 1 ? Device() : Grant();
            using var registration = token.Register(() => cancelled.TrySetResult());
            return await pending.Task;
        });
        using var portal = new NousPortal(auth, Models());
        await portal.SignInAsync(_ => { }, Token);
        var rotate = portal.RefreshAsync(Token);
        portal.SignOut();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        pending.SetResult(Grant(Rotated, Next));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rotate);
        Assert.False(portal.IsSignedIn);
        Assert.Null(portal.ExpiresAt);
    }

    [Fact]
    public async Task AnExpiredRefreshGrantIsNotRedeemed()
    {
        var clock = new ManualClock();
        var auth = new Handler((n, _, _) => Task.FromResult(n == 1 ? Device() : Reply(new
        {
            access_token = Access, refresh_token = Refresh, expires_in = 900, refresh_token_expires_in = 950
        })));
        using var portal = new NousPortal(auth, Models(), clock);
        await portal.SignInAsync(_ => { }, Token);
        clock.Advance(951);
        Assert.False(portal.IsSignedIn);
        var expired = await Assert.ThrowsAsync<PortalException>(() => portal.RefreshAsync(Token));
        Assert.True(expired.RequiresSignIn);
        Assert.Equal(2, auth.Requests.Count);
    }

    [Fact]
    public async Task AnAccessTokenWithoutRefreshExpiresWithoutIssuingARefreshRequest()
    {
        var clock = new ManualClock();
        var auth = new Handler((n, _, _) => Task.FromResult(n == 1 ? Device() : Grant(refresh: null)));
        using var portal = new NousPortal(auth, Models(), clock);
        await portal.SignInAsync(_ => { }, Token);
        clock.Advance(780);
        var expired = await Assert.ThrowsAsync<PortalException>(() => portal.InferenceClient.GetAsync("models", Token));
        Assert.True(expired.RequiresSignIn);
        Assert.False(portal.IsSignedIn);
        Assert.Equal(2, auth.Requests.Count);
    }
}
