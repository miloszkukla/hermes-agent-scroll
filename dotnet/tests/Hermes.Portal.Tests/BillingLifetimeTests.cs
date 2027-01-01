using static Hermes.Portal.Tests.Fixture;

namespace Hermes.Portal.Tests;

public sealed class BillingLifetimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadNeedsAnExistingLoginAndCannotStartOrRefreshOne(bool plan)
    {
        var clock = new ManualClock();
        var auth = Login();
        using var portal = new NousPortal(auth, Models(), clock);
        Task Read() => plan ? portal.GetBillingPlanAsync(Token) : portal.GetBillingOverviewAsync(Token);
        await Assert.ThrowsAsync<PortalException>(Read);
        Assert.Empty(auth.Requests);
        await portal.SignInAsync(_ => { }, Token);
        clock.Advance(901);
        await Assert.ThrowsAsync<PortalException>(Read);
        portal.SignOut();
        await Assert.ThrowsAsync<PortalException>(Read);
        Assert.Equal(2, auth.Requests.Count);
    }

    [Theory]
    [InlineData("expiry")]
    [InlineData("sign-out")]
    [InlineData("replace")]
    [InlineData("rotate")]
    [InlineData("dispose")]
    public async Task VisibleDataRetiresWithTheOriginalGrant(string change)
    {
        var clock = new ManualClock();
        var auth = new Handler((n, call, _) => Task.FromResult(call.Url switch
        {
            DeviceUrl => Device(),
            TokenUrl => n == 2 ? Grant() : Grant(Rotated, Next),
            _ => Reply(new { balanceUsd = "271.92", current = new { tierId = "id", tierName = "Ultra" } })
        }));
        using var portal = new NousPortal(auth, Models(), clock);
        await portal.SignInAsync(_ => { }, Token);
        var state = await portal.GetBillingOverviewAsync(Token);
        var plan = await portal.GetBillingPlanAsync(Token);
        Assert.Equal(271.92m, state.BalanceUsd);
        Assert.Contains("Ultra", plan.Details);
        switch (change)
        {
            case "expiry": clock.Advance(900); break;
            case "sign-out": portal.SignOut(); break;
            case "replace": await portal.SignInAsync(_ => { }, Token); break;
            case "rotate": await portal.RefreshAsync(Token); break;
            case "dispose": portal.Dispose(); break;
        }
        Assert.False(state.IsCurrent);
        Assert.False(plan.IsCurrent);
        Assert.Empty(state.Rows);
        Assert.Empty(plan.Rows);
        Assert.Null(state.BalanceUsd);
        Assert.DoesNotContain("271.92", state.Details);
        Assert.DoesNotContain("Ultra", plan.Details);
    }

    [Theory]
    [InlineData("sign-out", false)]
    [InlineData("replace", true)]
    [InlineData("caller", true)]
    [InlineData("timeout", false)]
    [InlineData("dispose", true)]
    public async Task CancellationDiscardsAnUncooperativeLateResponse(string reason, bool plan)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var clock = new ManualClock();
        var deferred = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auth = new Handler((n, call, _) => call.Url switch
        {
            DeviceUrl => Task.FromResult(Device()),
            TokenUrl => Task.FromResult(n == 2 ? Grant() : Grant(Rotated, Next)),
            _ => deferred.Task
        });
        using var portal = new NousPortal(auth, Models(), clock);
        await portal.SignInAsync(_ => { }, Token);
        Task read = plan ? portal.GetBillingPlanAsync(request.Token) : portal.GetBillingOverviewAsync(request.Token);
        Assert.Equal(3, auth.Requests.Count);
        Assert.False(read.IsCompleted);
        try
        {
            switch (reason)
            {
                case "sign-out": portal.SignOut(); break;
                case "replace": await portal.SignInAsync(_ => { }, Token); break;
                case "caller": await request.CancelAsync(); break;
                case "timeout": clock.Advance(15); break;
                case "dispose": portal.Dispose(); break;
            }
            Task Wait() => read.WaitAsync(TimeSpan.FromSeconds(5), Token);
            if (reason == "timeout")
                Safe(await Assert.ThrowsAsync<PortalException>(Wait));
            else
                Safe(await Assert.ThrowsAnyAsync<OperationCanceledException>(Wait));
            Assert.Single(auth.Requests, call => call.Method == "GET");
        }
        finally { deferred.SetResult(Reply(new { balanceUsd = "99", current = (object?)null })); }
    }

    [Fact]
    public async Task LateResponseAfterConcurrentRotationCannotDisplayOrRevokeTheNewLogin()
    {
        var deferred = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auth = new Handler((n, _, _) => n switch
        {
            1 => Task.FromResult(Device()),
            2 => Task.FromResult(Grant()),
            3 => deferred.Task,
            4 => Task.FromResult(Grant(Rotated, Next)),
            _ => Task.FromResult(Reply(new { balanceUsd = "24" }))
        });
        using var portal = new NousPortal(auth, Models());
        await portal.SignInAsync(_ => { }, Token);
        var read = portal.GetBillingOverviewAsync(Token);
        await portal.RefreshAsync(Token);
        deferred.SetResult(Reply(new { balanceUsd = "12" }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.True(portal.IsSignedIn);
        Assert.Equal(24m, (await portal.GetBillingOverviewAsync(Token)).BalanceUsd);
        Assert.Equal("Bearer " + Rotated, auth.Requests.Last().Authorization);
    }
}
