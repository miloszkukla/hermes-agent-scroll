using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Web.Tests;

public sealed partial class WebToolsTests : IDisposable
{
    private sealed class OfflineHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-web-");
    private readonly ConcurrentQueue<ApprovalRequest> _prompts = new();
    private readonly ConcurrentQueue<Uri> _sent = new();
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private const string Url = "https://docs.example.org/guide";
    private const string Secret = "opaque-provider-token-value";
    private string Profile => Path.Combine(_home.FullName, "web.json");

    private Func<ApprovalRequest, bool> _approve = _ => true;
    private Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send =
        (_, _) => throw new InvalidOperationException("No HTTP request was expected.");

    public void Dispose() => _home.Delete(true);

    private Task<bool> Approve(ApprovalRequest request, CancellationToken token)
    {
        _prompts.Enqueue(request);
        return Task.FromResult(_approve(request));
    }

    private async Task<WebTools> OpenAsync(object? config = null)
    {
        File.WriteAllText(Profile, JsonSerializer.Serialize(config ?? new { enabled = true }));
        return await WebTools.OpenCoreAsync(_home.FullName, Approve, TestToken, [Secret], new OfflineHandler((request, token) =>
        {
            _sent.Enqueue(request.RequestUri!);
            return _send(request, token);
        }));
    }

    private static ToolCall Fetch(params object[] urls) => new("id", "web_extract", JsonSerializer.Serialize(new { urls }));
    private static ToolCall Search(string query = "example", int limit = 5) =>
        new("id", "web_search", JsonSerializer.Serialize(new { query, limit }));
    private static Task<HttpResponseMessage> Response(string text, string type = "text/plain") =>
        Task.FromResult(new HttpResponseMessage { Content = new StringContent(text, Encoding.UTF8, type) });
    private static Task<HttpResponseMessage> Redirect(string target)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.Location = new Uri(target, UriKind.RelativeOrAbsolute);
        return Task.FromResult(response);
    }
    private static JsonElement Data(ToolResult result) => JsonSerializer.Deserialize<JsonElement>(result.Content);

    [Fact]
    public void DesktopValidationRequiresNeitherCredentialsNorAReachableEndpoint()
    {
        WebTools.ValidateConfiguration("{}");
        WebTools.ValidateConfiguration("""{"enabled":true,"search_backend":"tavily","key_variable":"UNSET_WEB_KEY"}""");
        WebTools.ValidateConfiguration("""{"enabled":true,"search_backend":"searxng","searxng_url":"https://search.invalid"}""");
        WebTools.ValidateConfiguration("""{"enabled":true,"search_backend":"searxng","searxng_url":"http://127.0.0.1:8080"}""");
        Assert.Empty(_sent);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("""{"enabled":true,"enabled":false}""")]
    [InlineData("""{"enabled":false,"timeout":-1}""")]
    [InlineData("""{"search_backend":"tavily","key_variable":"not a variable"}""")]
    [InlineData("""{"search_backend":"searxng","searxng_url":"http://example.org/search"}""")]
    [InlineData("""{"search_backend":"searxng","searxng_url":"https://example.org/search?key=secret"}""")]
    [InlineData("""{"search_backend":"searxng","searxng_url":"https://10.1.1.1/search"}""")]
    [InlineData("""{"blocked_domains":["https://example.org"]}""")]
    [InlineData("""{"allowed_domains":[null]}""")]
    public void DesktopValidationRejectsInvalidConfiguration(string json)
    {
        var error = Record.Exception(() => WebTools.ValidateConfiguration(json));
        Assert.True(error is InvalidDataException or JsonException, error?.ToString());
    }

    [Fact]
    public void OversizeProfileRejectedBeforeParsing() =>
        Assert.Throws<InvalidDataException>(() => WebTools.ValidateConfiguration("{}" + new string(' ', 65_536)));

    [Fact]
    public async Task DisabledOrUnattendedCallsDoNotExposeTools()
    {
        using var missing = await WebTools.OpenAsync(_home.FullName, Approve, TestToken);
        using var disabled = await OpenAsync(new { enabled = false });
        File.WriteAllText(Profile, """{"enabled":true,"search_backend":"tavily","keyless":true}""");
        using var unattended = await WebTools.OpenAsync(_home.FullName, null, TestToken);
        foreach (var tools in new[] { missing, disabled, unattended })
        {
            Assert.Empty(tools.Definitions);
            Assert.True((await tools.ExecuteAsync(Fetch(Url), TestToken)).IsError);
        }
        Assert.Empty(_prompts);
        Assert.Empty(_sent);
    }

    [Theory]
    [InlineData("""{"enabled":true,"enabled":false}""")]
    [InlineData("""{"enabled":true,"search_backend":"unknown"}""")]
    [InlineData("""{"enabled":true,"extract_backend":"unknown"}""")]
    [InlineData("""{"enabled":true,"search_backend":"brave-free","keyless":true}""")]
    [InlineData("""{"enabled":true,"api_key":"secret"}""")]
    [InlineData("""{"enabled":true,"allowed_domains":["*.invalid"]}""")]
    [InlineData("""{"enabled":true,"timeout":0}""")]
    public async Task InvalidProfilesAreDisabledWithoutApproval(string json)
    {
        File.WriteAllText(Profile, json);
        using var tools = await WebTools.OpenAsync(_home.FullName, Approve, TestToken);
        Assert.Empty(tools.Definitions);
        Assert.Contains("web.json", Assert.Single(tools.Warnings));
        Assert.Empty(_prompts);
    }

    [Fact]
    public async Task MissingSearchKeyLeavesExtractionAvailableWithoutSelectingOtherProviders()
    {
        var variable = "HERMES_WEB_MISSING_" + Guid.NewGuid().ToString("N");
        using var tools = await OpenAsync(new { enabled = true, search_backend = "brave-free", key_variable = variable });
        Assert.Contains(variable, Assert.Single(tools.Warnings));
        Assert.Equal("web_extract", Assert.Single(tools.Definitions).Name);
        Assert.True((await tools.ExecuteAsync(Search(), TestToken)).IsError);
        Assert.Empty(_sent);
    }

    [Fact]
    public async Task RejectedAndMalformedCallsAreNeverSent()
    {
        using var tools = await OpenAsync(new { enabled = true, search_backend = "tavily", keyless = true });
        foreach (var call in new[]
        {
            Search("  "), Search(Secret), Search("api_key=example"),
            Fetch(Url, "https://docs.example.org/?token=hidden"),
            Fetch(Url, $"https://example.org/{Secret}"), Fetch("http://127.0.0.1/"),
            Fetch(Url, Url, Url, Url, Url, Url), Fetch(), new ToolCall("id", "web_extract", "null"),
            new ToolCall("id", "web_search", """{"query":"a","query":"b"}""")
        })
        {
            var result = await tools.ExecuteAsync(call, TestToken);
            Assert.True(result.IsError, result.Content);
            Assert.DoesNotContain(Secret, result.Content);
        }
        Assert.Empty(_prompts);
        _approve = _ => false;
        Assert.True((await tools.ExecuteAsync(Search(), TestToken)).IsError);
        Assert.True((await tools.ExecuteAsync(Fetch(Url), TestToken)).IsError);
        Assert.Equal(2, _prompts.Count);
        Assert.Empty(_sent);
    }

    [Fact]
    public async Task TavilyKeylessSearchNormalizesHitsAndCoalescesOnlyApprovedRequests()
    {
        using var tools = await OpenAsync(new { enabled = true, search_backend = "tavily", keyless = true, extract_backend = "none" });
        _send = async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.tavily.com/search", request.RequestUri!.AbsoluteUri);
            Assert.Equal("keyless", Assert.Single(request.Headers.GetValues("X-Tavily-Access-Mode")));
            Assert.Null(request.Headers.Authorization);
            var body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal("Test Query", body.GetProperty("query").GetString());
            Assert.Equal(10, body.GetProperty("max_results").GetInt32());
            Assert.False(body.GetProperty("include_images").GetBoolean());
            return await Response("""
                {"results":[
                  {"url":"https://127.0.0.1/","title":"local"},
                  {"url":"https://example.org/1","title":"<b>Result</b>","content":"A &amp; B"},
                  {"url":"https://example.org/2","title":"More","content":"api_key=private"},
                  {"url":"https://example.org/2","title":"duplicate"}
                ]}
                """, "application/json");
        };
        var first = await tools.ExecuteAsync(Search("Test Query", 1), TestToken);
        Assert.False(first.IsError, first.Content);
        var hit = Assert.Single(Data(first).GetProperty("data").GetProperty("web").EnumerateArray());
        Assert.Equal("Result", hit.GetProperty("title").GetString());
        Assert.Equal("A & B", hit.GetProperty("description").GetString());
        Assert.Equal(1, hit.GetProperty("position").GetInt32());
        var second = await tools.ExecuteAsync(Search("test   query", 2), TestToken);
        Assert.Equal(2, Data(second).GetProperty("data").GetProperty("web").GetArrayLength());
        Assert.DoesNotContain("private", second.Content);
        Assert.DoesNotContain("local", second.Content);
        Assert.Single(_sent);
        Assert.Equal(2, _prompts.Count);
        _approve = _ => false;
        Assert.True((await tools.ExecuteAsync(Search("test query"), TestToken)).IsError);
        Assert.Equal(3, _prompts.Count);
        Assert.Single(_sent);
        Assert.False(tools.HasTool("web_extract"));
    }

    [Theory]
    [InlineData("brave-free")]
    [InlineData("tavily")]
    public async Task ProviderKeysNeverReachExtractRequestsPromptsOrToolResults(string backend)
    {
        var key = "HERMES_WEB_TEST_" + Guid.NewGuid().ToString("N");
        const string token = "private-search-key-value";
        Environment.SetEnvironmentVariable(key, token);
        try
        {
            using var tools = await OpenAsync(new { enabled = true, search_backend = backend, key_variable = key });
            _send = (request, _) =>
            {
                if (request.RequestUri!.AbsoluteUri == Url)
                {
                    Assert.Null(request.Headers.Authorization);
                    Assert.False(request.Headers.Contains("X-Subscription-Token"));
                    return Response("Page contents " + token);
                }
                if (backend == "brave-free")
                {
                    Assert.Equal(HttpMethod.Get, request.Method);
                    Assert.Equal(token, Assert.Single(request.Headers.GetValues("X-Subscription-Token")));
                    Assert.Equal("?q=a%26b&count=20", request.RequestUri.Query);
                }
                else
                {
                    Assert.Equal("Bearer " + token, request.Headers.Authorization!.ToString());
                }
                var data = new { results = new[] { new { title = token, url = Url, content = "snippet", description = "snippet" } } };
                return Response(backend == "brave-free" ? JsonSerializer.Serialize(new { web = data }) : JsonSerializer.Serialize(data),
                    "application/json");
            };
            foreach (var call in new[] { Search("a&b", 50), Fetch(Url) })
            {
                var response = await tools.ExecuteAsync(call, TestToken);
                Assert.False(response.IsError, response.Content);
                Assert.DoesNotContain(token, response.Content);
            }
            Assert.All(_prompts, request => Assert.DoesNotContain(token, request.ToString()));
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, null);
        }
    }

    [Fact]
    public async Task SearxngUsesConfiguredEndpointAndReturnsHigherScoresFirst()
    {
        using var tools = await OpenAsync(new { enabled = true, search_backend = "searxng", searxng_url = "http://127.0.0.1:8080/" });
        _send = (request, _) =>
        {
            Assert.Equal("http://127.0.0.1:8080/search?q=sample&format=json&pageno=1", request.RequestUri!.AbsoluteUri);
            return Response("""
                {"results":[{"score":1,"title":"Lower","url":"https://example.org/low"},
                            {"score":3,"title":"Higher","url":"https://example.org/high"}]}
                """, "application/json");
        };
        var result = await tools.ExecuteAsync(Search("sample", 1), TestToken);
        Assert.Contains("Higher", result.Content);
        Assert.DoesNotContain("Lower", result.Content);
        Assert.True((await tools.ExecuteAsync(Fetch("http://127.0.0.1:8080/search"), TestToken)).IsError);
        Assert.Single(_sent);
    }

    [Fact]
    public async Task EmptyAndFailedSearchResponsesAreNotCached()
    {
        using var tools = await OpenAsync(new { enabled = true, search_backend = "tavily", keyless = true });
        _send = (_, _) => Response("""{"results":[]}""", "application/json");
        var first = await tools.ExecuteAsync(Search(), TestToken);
        Assert.True(first.IsError);
        Assert.Contains("No matching", first.Content);
        _send = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(Secret)
        });
        var denied = await tools.ExecuteAsync(Search(), TestToken);
        Assert.True(denied.IsError);
        Assert.DoesNotContain(Secret, denied.Content);
        Assert.Equal(2, _sent.Count);
    }
}
