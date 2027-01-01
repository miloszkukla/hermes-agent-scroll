using System.Net;
using static Hermes.Portal.Tests.Fixture;

namespace Hermes.Portal.Tests;

public sealed class SideInferenceTests
{
    [Fact]
    public async Task RejectedSideQuestionCannotRefreshOrReplayAndDoesNotBreakThePrimaryClient()
    {
        var auth = Login();
        var model = new Handler((number, _, _) => Task.FromResult(number == 1
            ? Error("rejected", HttpStatusCode.Unauthorized)
            : Reply(new { data = new[] { "local" } })));
        using var portal = new NousPortal(auth, model);
        await portal.SignInAsync(_ => { }, Token);
        using (var side = portal.CreateSideClient())
        {
            using var body = new StringContent("Question");
            var failure = await Assert.ThrowsAsync<PortalException>(() => side.PostAsync("chat/completions", body, Token));
            Safe(failure);
            Assert.Equal("authorization_failed", failure.Code);
            Assert.False(failure.Retryable);
            using var duplicate = new StringContent("Retry");
            await Assert.ThrowsAsync<PortalException>(() => side.PostAsync("chat/completions", duplicate, Token));
        }
        Assert.Equal(2, auth.Requests.Count);
        Assert.Equal("Question", Assert.Single(model.Requests).Body);
        using var result = await portal.InferenceClient.GetAsync("models", Token);
        Assert.True(result.IsSuccessStatusCode);
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact]
    public async Task ASecondLoginCannotInheritAnEarlierSideQuestion()
    {
        var auth = new Handler((n, _, _) => Task.FromResult(n switch
        {
            1 or 3 => Device(), 2 => Grant(), _ => Grant(Rotated, Next)
        }));
        var model = Models();
        using var portal = new NousPortal(auth, model);
        await portal.SignInAsync(_ => { }, Token);
        using var prior = portal.CreateSideClient();
        await portal.SignInAsync(_ => { }, Token);
        using var privateInput = new StringContent("Earlier chat");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prior.PostAsync("chat/completions", privateInput, Token));
        Assert.Empty(model.Requests);
        using var current = portal.CreateSideClient();
        using var body = new StringContent("New chat");
        using var result = await current.PostAsync("chat/completions", body, Token);
        Assert.True(result.IsSuccessStatusCode);
        Assert.Equal("Bearer " + Rotated, Assert.Single(model.Requests).Authorization);
    }

    [Fact]
    public async Task SideQuestionMayRotateBeforeItsOnlyPostAndStillEnforcesEndpointChecks()
    {
        var clock = new ManualClock();
        var auth = new Handler((n, _, _) => Task.FromResult(n switch
        {
            1 => Device(), 2 => Grant(), _ => Grant(Rotated, Next)
        }));
        var model = Models();
        using var portal = new NousPortal(auth, model, clock);
        await portal.SignInAsync(_ => { }, Token);
        using var side = portal.CreateSideClient();
        clock.Advance(800);
        await Assert.ThrowsAsync<PortalException>(() => side.GetAsync("models", Token));
        using var wrong = new StringContent("Never");
        await Assert.ThrowsAsync<PortalException>(() => side.PostAsync("https://other.invalid/chat/completions", wrong, Token));
        Assert.Equal(2, auth.Requests.Count);
        Assert.Empty(model.Requests);
        using var request = new StringContent("Side question");
        using var response = await side.PostAsync("chat/completions", request, Token);
        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(3, auth.Requests.Count);
        Assert.Equal("Bearer " + Rotated, Assert.Single(model.Requests).Authorization);
        Assert.Null(response.RequestMessage!.Headers.Authorization);
    }
}
