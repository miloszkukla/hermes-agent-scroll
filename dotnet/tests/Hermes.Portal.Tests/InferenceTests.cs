using System.Net;
using System.Text;
using static Hermes.Portal.Tests.Fixture;

namespace Hermes.Portal.Tests;

public sealed class InferenceTests
{
    private const string Base = "https://inference-api.nousresearch.com/v1";
    private const string Payload = """{"model":"offline","stream":true,"messages":[{"role":"user","content":"Blue?"}]}""";

    [Theory]
    [InlineData(Base, true)]
    [InlineData(Base + "/", true)]
    [InlineData(null, false)]
    [InlineData("http://inference-api.nousresearch.com/v1", false)]
    [InlineData("https://inference-api.nousresearch.com.untrusted.invalid/v1", false)]
    [InlineData(Base + "?x=y", false)]
    [InlineData(Base + "/chat/completions", false)]
    public void PortalUseIsLimitedToAnExplicitNousConfiguration(string? address, bool expected) =>
        Assert.Equal(expected, NousPortal.IsInferenceEndpoint(address));

    [Theory]
    [InlineData("GET", "http://inference-api.nousresearch.com/v1/models")]
    [InlineData("GET", "https://inference-api.nousresearch.com@untrusted.invalid/v1/models")]
    [InlineData("GET", "https://inference-api.nousresearch.com:555/v1/models")]
    [InlineData("GET", "https://inference-api.nousresearch.com.untrusted.invalid/v1/models")]
    [InlineData("GET", "https://portal.nousresearch.com/api/oauth/token")]
    [InlineData("GET", "models?override=value")]
    [InlineData("GET", "models#fragment")]
    [InlineData("GET", "chat/completions")]
    [InlineData("POST", "models")]
    [InlineData("POST", "responses")]
    [InlineData("POST", "chat/completions", "Authorization")]
    [InlineData("POST", "chat/completions", "x-api-key")]
    [InlineData("POST", "chat/completions", "x-nous-refresh-token")]
    [InlineData("GET", "models", "Host")]
    public async Task InvalidRoutesOrCallerSuppliedCredentialsAreRejectedBeforeRefresh(string method, string uri, string? header = null)
    {
        var clock = new ManualClock();
        var auth = Login();
        var models = Models();
        using var portal = new NousPortal(auth, models, clock);
        await portal.SignInAsync(_ => { }, Token);
        clock.Advance(800);
        using var request = new HttpRequestMessage(new HttpMethod(method), uri);
        if (header != null) request.Headers.Add(header, "untrusted.invalid");
        if (method == "POST") request.Content = new StringContent(Payload);
        var problem = await Assert.ThrowsAsync<PortalException>(() => portal.InferenceClient.SendAsync(request, Token));
        Assert.Equal("invalid_endpoint", problem.Code);
        Safe(problem);
        Assert.Empty(models.Requests);
        Assert.Equal(2, auth.Requests.Count);
    }

    [Fact]
    public async Task AnExplicitUnauthorizedResponseIsRetriedOnceWithTheSameBodyAndAPrivateNewBearer()
    {
        var auth = new Handler((n, _, _) => Task.FromResult(n switch
        {
            1 => Device(), 2 => Grant(), _ => Grant(Rotated, Next)
        }));
        var model = new Handler((n, _, _) => Task.FromResult(n == 1 ?
            Error("invalid_token", HttpStatusCode.Unauthorized) : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            }));
        using var portal = new NousPortal(auth, model);
        await portal.SignInAsync(_ => { }, Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
        {
            Content = new StringContent(Payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new("text/event-stream"));
        using var result = await portal.InferenceClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Token);
        Assert.Equal("data: [DONE]\n\n", await result.Content.ReadAsStringAsync(Token));
        Assert.Same(request, result.RequestMessage);
        Assert.Null(request.Headers.Authorization);
        Assert.Null(portal.InferenceClient.DefaultRequestHeaders.Authorization);
        Assert.Equal(3, auth.Requests.Count);
        Assert.Equal(["Bearer " + Access, "Bearer " + Rotated], model.Requests.Select(call => call.Authorization));
        Assert.All(model.Requests, call =>
        {
            Assert.Equal("POST", call.Method);
            Assert.Equal(Base + "/chat/completions", call.Url);
            Assert.Equal(Payload, call.Body);
            Assert.Null(call.RefreshHeader);
        });
    }

    [Fact]
    public async Task ALateUnauthorizedResponseUsesTheNewGrantWithoutAnotherRefresh()
    {
        var auth = new Handler((n, _, _) => Task.FromResult(n switch
        {
            1 => Device(), 2 => Grant(), _ => Grant(Rotated, Next)
        }));
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Handler((n, _, _) => n == 1 ? pending.Task : Task.FromResult(
            n == 2 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : Reply(new { data = new[] { "local" } })));
        using var portal = new NousPortal(auth, model);
        await portal.SignInAsync(_ => { }, Token);
        var first = portal.InferenceClient.GetAsync("models", Token);
        using var second = await portal.InferenceClient.GetAsync("models", Token);
        pending.SetResult(new(HttpStatusCode.Unauthorized));
        using var late = await first.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.True(second.IsSuccessStatusCode);
        Assert.True(late.IsSuccessStatusCode);
        Assert.Equal(3, auth.Requests.Count);
        Assert.Equal(["Bearer " + Access, "Bearer " + Access, "Bearer " + Rotated, "Bearer " + Rotated],
            model.Requests.Select(call => call.Authorization));
    }

    [Fact]
    public async Task RejectedFreshGrantEndsTheLoginWithoutAnAuthenticationLoop()
    {
        var auth = Login();
        var model = new Handler((_, _, _) => Task.FromResult(Error("denied", HttpStatusCode.Unauthorized)));
        using var portal = new NousPortal(auth, model);
        await portal.SignInAsync(_ => { }, Token);
        var problem = await Assert.ThrowsAsync<PortalException>(() => portal.InferenceClient.GetAsync("models", Token));
        Assert.True(problem.RequiresSignIn);
        Safe(problem);
        Assert.False(portal.IsSignedIn);
        await Assert.ThrowsAsync<PortalException>(() => portal.InferenceClient.GetAsync("models", Token));
        Assert.Equal(2, model.Requests.Count);
        Assert.Equal(3, auth.Requests.Count);
    }

    [Fact]
    public async Task RedirectsAreRejectedAndNeverFollowed()
    {
        var model = new Handler((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
        {
            Headers = { Location = new Uri("https://untrusted.invalid/" + Access) }
        }));
        using var portal = new NousPortal(Login(), model);
        await portal.SignInAsync(_ => { }, Token);
        var error = await Assert.ThrowsAsync<PortalException>(() => portal.InferenceClient.GetAsync("models", Token));
        Assert.Equal("unexpected_redirect", error.Code);
        Assert.Single(model.Requests);
        Safe(error);
    }

    [Fact]
    public async Task ConnectionLossNeitherReplaysThePostNorExposesTransportDetails()
    {
        var auth = Login();
        var model = new Handler((_, _, _) => throw new HttpRequestException(Access + Refresh));
        using var portal = new NousPortal(auth, model);
        await portal.SignInAsync(_ => { }, Token);
        using var body = new StringContent(Payload);
        var problem = await Assert.ThrowsAsync<HttpRequestException>(() =>
            portal.InferenceClient.PostAsync("chat/completions", body, Token));
        Safe(problem);
        Assert.Single(model.Requests);
        Assert.Equal(2, auth.Requests.Count);
        Assert.True(portal.IsSignedIn);
    }

    [Fact]
    public async Task SignOutCancelsInferenceWhileAwaitingTheModel()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Handler(async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        });
        using var portal = new NousPortal(Login(), model);
        await portal.SignInAsync(_ => { }, Token);
        var request = portal.InferenceClient.GetAsync("models", Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        portal.SignOut();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.False(portal.IsSignedIn);
        Assert.Single(model.Requests);
    }
}
