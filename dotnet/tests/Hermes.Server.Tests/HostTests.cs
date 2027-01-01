using System.Net;
using System.Net.Http.Headers;
using System.Text;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

public sealed class HostTests
{
    [Fact]
    public async Task DiscoveryExposesOnlyHealthWithoutAuthentication()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        Assert.Equal("127.0.0.1", api.Client.BaseAddress!.Host);
        api.Client.DefaultRequestHeaders.Authorization = null;
        foreach (var path in new[] { "/health", "/v1/health" })
        {
            var health = await api.SendAsync(HttpMethod.Get, path);
            Assert.Equal("ok", health.GetProperty("status").GetString());
            Assert.DoesNotContain("fixture", health.GetRawText());
        }
        foreach (var path in new[] { "/health/detailed", "/v1/models", "/api/sessions", "/api/jobs", "/v1/capabilities" })
        {
            using var response = await api.Client.GetAsync(path, Token);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.Equal("Bearer", response.Headers.WwwAuthenticate.Single().Scheme);
            Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        }
        var error = await api.SendAsync(HttpMethod.Post, "/api/gateway/attach?api_key=" + Key,
            expected: HttpStatusCode.Unauthorized);
        Assert.Equal("gateway_auth_failed", error.GetProperty("error").GetProperty("code").GetString());
        api.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong");
        await api.SendAsync(HttpMethod.Get, "/v1/models", expected: HttpStatusCode.Unauthorized);
        api.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Key);
        var models = await api.SendAsync(HttpMethod.Get, "/v1/models");
        Assert.Equal("hermes-agent", models.GetProperty("data")[0].GetProperty("id").GetString());
        var attach = await api.SendAsync(HttpMethod.Post, "/api/gateway/attach");
        Assert.NotEmpty(attach.GetProperty("ticket").GetString()!);
        Assert.DoesNotContain(Key, attach.GetRawText());
        Assert.Empty(api.Provider.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("a,b")]
    [InlineData("line\nbreak")]
    public async Task InvalidKeysFailBeforeBinding(string key)
    {
        await using var api = new ApiFixture();
        await Assert.ThrowsAsync<ArgumentException>(() => HermesApi.RunAsync(api.Host, key, 0, Token));
    }

    [Fact]
    public async Task RejectsOtherHostAndBrowserOrigin()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        api.Client.DefaultRequestHeaders.Host = "example.invalid";
        await api.SendAsync(HttpMethod.Get, "/health", expected: HttpStatusCode.Forbidden);
        api.Client.DefaultRequestHeaders.Host = null;
        api.Client.DefaultRequestHeaders.Add("Origin", "https://example.invalid");
        await api.SendAsync(HttpMethod.Get, "/api/sessions", expected: HttpStatusCode.Forbidden);
        await api.SendAsync(HttpMethod.Post, "/api/gateway/attach", expected: HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{\"messages\":[],\"messages\":[]}")]
    [InlineData("{\"messages\":[{\"role\":\"system\",\"content\":\"start\"}]}")]
    [InlineData("{\"messages\":[{\"role\":\"user\",\"content\":\"x\"}],\"stream\":\"yes\"}")]
    [InlineData("{\"messages\":[{\"role\":\"user\",\"content\":\"x\"}],\"tools\":[]}")]
    [InlineData("{\"messages\":[{\"role\":\"user\",\"content\":\"x\"}],\"api_key\":\"wrong\"}")]
    [InlineData("{\"messages\":[{\"role\":\"user\",\"content\":\"x\"}],\"base_url\":\"http://example.invalid\"}")]
    public async Task BadJsonOrUnsupportedControlsDoNotCreateSessions(string body)
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await api.Client.PostAsync("/v1/chat/completions", content, Token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(api.Host.Store.List());
        Assert.Empty(api.Provider.Calls);
    }
}
