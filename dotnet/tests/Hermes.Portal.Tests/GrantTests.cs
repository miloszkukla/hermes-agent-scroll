using System.Net;
using System.Text;
using static Hermes.Portal.Tests.Fixture;

namespace Hermes.Portal.Tests;

public sealed class GrantTests
{
    [Theory]
    [InlineData("missing-scope", "invalid_scope")]
    [InlineData("wrong-scope", "invalid_scope")]
    [InlineData("mixed-scope", "invalid_scope")]
    [InlineData("conflicting-scope", "invalid_scope")]
    [InlineData("array-scope", "invalid_token")]
    [InlineData("wrong-type", "invalid_token")]
    [InlineData("malformed-type", "invalid_token")]
    [InlineData("malformed-refresh", "invalid_token")]
    [InlineData("malformed-jwt", "invalid_token")]
    [InlineData("invalid-encoding", "invalid_token")]
    [InlineData("expired", "invalid_token")]
    [InlineData("malformed-exp", "invalid_token")]
    [InlineData("malformed-iat", "invalid_token")]
    [InlineData("negative-lifetime", "invalid_token")]
    [InlineData("excessive-lifetime", "invalid_token")]
    [InlineData("unknown-expiration", "invalid_token")]
    [InlineData("excessive-size", "invalid_token")]
    [InlineData("duplicate-fields", "invalid_token")]
    public async Task NeverUseAnInvalidOrOverlyBroadDeviceGrant(string defect, string expected)
    {
        var auth = new Handler((number, _, _) => Task.FromResult(number == 1 ? Device() : defect switch
        {
            "missing-scope" => Grant(Jwt(new { sub = "agent" })),
            "wrong-scope" => Grant(Jwt(new { scope = "billing:manage" })),
            "mixed-scope" => Grant(Jwt(new { scp = new[] { Invoke, "cloud:manage" } })),
            "conflicting-scope" => Reply(new { scope = "cloud:manage", access_token = Access, expires_in = 900 }),
            "array-scope" => Grant(Jwt(new { scp = new object[] { Invoke, 42 } })),
            "wrong-type" => Reply(new { token_type = "Basic", access_token = Access, expires_in = 900 }),
            "malformed-type" => Reply(new { token_type = 42, access_token = Access, expires_in = 900 }),
            "malformed-refresh" => Reply(new { refresh_token = 42, access_token = Access, expires_in = 900 }),
            "malformed-jwt" => Grant("malformed.scope"),
            "invalid-encoding" => Grant("TEST.a.FIXTURE"),
            "expired" => Grant(Jwt(new { scope = Invoke, exp = 0 }), refresh: null),
            "malformed-exp" => Grant(Jwt(new { scope = Invoke, exp = "invalid" })),
            "malformed-iat" => Grant(Jwt(new { scope = Invoke, iat = false, exp = 900 })),
            "negative-lifetime" => Grant(Jwt(new { scope = Invoke, iat = 900, exp = 300 })),
            "excessive-lifetime" => Reply(new { access_token = Access, expires_in = long.MaxValue }),
            "unknown-expiration" => Reply(new { access_token = Access }),
            "excessive-size" => Reply(new { access_token = Access, expires_in = 900, detail = new string('x', 65536) }),
            "duplicate-fields" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"access_token":"{{Access}}","expires_in":2,"expires_in":900}""",
                    Encoding.UTF8, "application/json")
            },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        }));
        var model = Models();
        using var portal = new NousPortal(auth, model);
        var error = await Assert.ThrowsAsync<PortalException>(() => portal.SignInAsync(_ => { }, Token));
        Assert.Equal(expected, error.Code);
        Assert.True(error.RequiresSignIn);
        Assert.False(portal.IsSignedIn);
        Assert.Equal(2, auth.Requests.Count);
        Assert.Empty(model.Requests);
        Safe(error);
    }

    [Fact]
    public async Task AnOpaqueBootstrapTokenMustBeExchangedAndNeverGoesToInference()
    {
        var auth = new Handler((n, _, _) => Task.FromResult(n switch
        {
            1 => Device(),
            2 => Reply(new { access_token = "OPAQUE", scope = Invoke, refresh_token = Refresh, expires_in = 900 }),
            _ => Grant(Rotated, Next)
        }));
        var model = Models();
        using var portal = new NousPortal(auth, model);
        await portal.SignInAsync(_ => { }, Token);
        Assert.True(portal.IsSignedIn);
        Assert.Equal(3, auth.Requests.Count);
        Assert.Equal(Refresh, auth.Requests.Last().RefreshHeader);
        using var result = await portal.InferenceClient.GetAsync("models", Token);
        Assert.Equal("Bearer " + Rotated, Assert.Single(model.Requests).Authorization);
    }

    [Fact]
    public async Task AnInvalidRefreshResultIsNeverRetriedAgainstTheSameGrant()
    {
        var auth = new Handler((n, _, _) => Task.FromResult(n switch
        {
            1 => Device(),
            2 => Grant(),
            _ => Grant(Jwt(new { scope = Invoke + " billing:manage" }), Next)
        }));
        using var portal = new NousPortal(auth, Models());
        await portal.SignInAsync(_ => { }, Token);
        var error = await Assert.ThrowsAsync<PortalException>(() => portal.RefreshAsync(Token));
        Assert.Equal("invalid_scope", error.Code);
        Assert.True(error.RequiresSignIn);
        Assert.False(portal.IsSignedIn);
        await Assert.ThrowsAsync<PortalException>(() => portal.RefreshAsync(Token));
        Assert.Equal(3, auth.Requests.Count);
        Safe(error);
    }

    [Fact]
    public async Task ATimeoutAfterSendingTheRefreshGrantRequiresSignIn()
    {
        var clock = new ManualClock();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var auth = new Handler(async (number, _, token) =>
        {
            if (number < 3) return number == 1 ? Device() : Grant();
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        });
        using var portal = new NousPortal(auth, Models(), clock);
        await portal.SignInAsync(_ => { }, Token);
        var rotation = portal.RefreshAsync(Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        clock.Advance(16);
        var error = await Assert.ThrowsAsync<PortalException>(() => rotation.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.Equal("refresh_uncertain", error.Code);
        Assert.True(error.RequiresSignIn);
        Assert.False(portal.IsSignedIn);
        Assert.Equal(3, auth.Requests.Count);
        Safe(error);
    }
}
