using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Web.Tests;

public sealed partial class WebToolsTests
{
    private const string ReaderSettings = """{"enabled":true,"browser_enabled":true}""";
    private readonly ConcurrentQueue<ApprovalRequest> _reviews = new();
    private static TimeSpan TestTimeout => TimeSpan.FromSeconds(10);

    private async Task<WebReader> ConnectAsync(string settings = ReaderSettings)
    {
        File.WriteAllText(Profile, settings);
        var reader = await WebReader.CreateAsync(_home.FullName, [Secret], TestToken);
        reader.HandlerFactory = () => new OfflineHandler((request, token) =>
        {
            _sent.Enqueue(request.RequestUri!);
            return _send(request, token);
        });
        return reader;
    }

    private Task<WebTools> AttachAsync(WebReader reader, ApprovalHandler? review = null,
        Func<IReadOnlyList<string>>? check = null) =>
        WebTools.OpenAsync(_home.FullName, Approve, TestToken, [Secret], new(reader, check ?? (() => [Secret]), (request, token) =>
        {
            _reviews.Enqueue(request);
            return review?.Invoke(request, token) ?? Task.FromResult(true);
        }));

    private static void Withheld(ToolResult result)
    {
        Assert.True(result.IsError);
        Assert.Equal("""{"success":false}""", result.Content);
        Assert.Null(result.Attachments);
    }

    [Fact]
    public async Task ReaderOnlyPublishesTheExactReviewedInertTextAndPermittedLinksAcrossAttachedTurns()
    {
        using var reader = await ConnectAsync();
        Assert.False(reader.Closed);
        Assert.Equal(0, reader.PageCount);
        Assert.Empty(_sent);
        var requests = new List<string>();
        _send = (request, _) =>
        {
            requests.Add(request.Method + " " + request.Headers);
            return request.RequestUri!.AbsolutePath == "/guide"
                ? Response($"""
                    <title>Welcome {Secret}</title><body>Read {Secret} and <b>password=private-value</b>
                    <script>run-code</script><form>submit-it</form><iframe src="/should-never-load">frame-data</iframe>
                    <img src="/should-never-load"><a href="/guide2">Continue</a>
                    <a href="http://127.0.0.1/">Local</a><a href="/?inner={Secret}">Known secret</a>
                    <a href="/?api_key=another-secret">Key</a><a href="/handler" onclick="run()">Click</a></body>
                    """, "text/html")
                : Response("Second document");
        };
        string reference;
        using (var first = await AttachAsync(reader))
        {
            Assert.True(first.ReaderAttached);
            await first.EnsureReaderAsync(TestToken);
            var view = await ViewAsync(first, Navigate());
            Assert.Equal(1, reader.PageCount);
            var consent = Assert.Single(_reviews);
            Assert.Equal("browser_publish", consent.ToolName);
            Assert.Equal(view.GetRawText(), consent.Details);
            Assert.Equal("browser_navigate", Assert.Single(_prompts).ToolName);
            Assert.Equal("Welcome ***", view.GetProperty("title").GetString());
            Assert.Contains("Read ***", Text(view));
            foreach (var forbidden in new[] { Secret, "private-value", "another-secret", "127.0.0.1", "run-code",
                         "submit-it", "frame-data", "should-never-load", "handler" })
                Assert.DoesNotContain(forbidden, consent.Details);
            var link = Assert.Single(view.GetProperty("links").EnumerateArray());
            Assert.Equal(Url + "2", link.GetProperty("url").GetString());
            reference = Reference(view);
            Assert.Contains($"[ref={reference}]", Text(view));
        }
        using (var ordinary = await OpenAsync(new { enabled = true, browser_enabled = true }))
        {
            Assert.False(ordinary.ReaderAttached);
            Assert.True((await ordinary.ExecuteAsync(Browse("snapshot"), TestToken)).IsError);
            Assert.True((await ordinary.ExecuteAsync(Click(reference), TestToken)).IsError);
        }
        using var second = await AttachAsync(reader);
        Assert.Equal("Second document", Text(await ViewAsync(second, Click(reference))));
        Assert.Equal(2, reader.PageCount);
        Withheld(await second.ExecuteAsync(Click(reference), TestToken));
        var back = await ViewAsync(second, Browse("back"));
        Assert.Equal(1, reader.PageCount);
        Assert.NotEqual(reference, Reference(back));
        Withheld(await second.ExecuteAsync(Click(reference), TestToken));
        Assert.Equal(back.GetRawText(), _reviews.Last().Details);
        Assert.Equal(new[] { "browser_navigate", "browser_click", "browser_back" }, _prompts.Select(p => p.ToolName));
        Assert.Equal(3, _reviews.Count);
        Assert.Equal(new[] { Url, Url + "2" }, _sent.Select(url => url.AbsoluteUri));
        Assert.All(requests, request =>
        {
            Assert.StartsWith("GET ", request);
            Assert.DoesNotContain("Cookie", request);
            Assert.DoesNotContain("Authorization", request);
        });
    }

    [Fact]
    public async Task ReaderBackRestoresScrollAndEightPageBoundDoesNotEvictOnDeniedNavigation()
    {
        using var reader = await ConnectAsync();
        _send = (request, _) => Response(new string('x', 4000) + request.RequestUri!.AbsolutePath);
        for (var index = 1; index <= 10; index++)
        {
            using var tools = await AttachAsync(reader);
            await ViewAsync(tools, Navigate(Url + index));
            Assert.Equal("/guide" + index, Text(await ViewAsync(tools, Scroll())));
            Assert.Equal(Math.Min(index, 8), reader.PageCount);
        }
        using var denied = await AttachAsync(reader, (_, _) => Task.FromResult(false));
        Withheld(await denied.ExecuteAsync(Navigate(Url + "11"), TestToken));
        Withheld(await denied.ExecuteAsync(Browse("back"), TestToken));
        for (var index = 10; index >= 3; index--)
        {
            using var tools = await AttachAsync(reader);
            var next = index == 10 ? Browse("snapshot") : Browse("back");
            Assert.Equal("/guide" + index, Text(await ViewAsync(tools, next)));
            Assert.Equal(index - 2, reader.PageCount);
        }
        Withheld(await denied.ExecuteAsync(Browse("back"), TestToken));
        Assert.Equal(11, _sent.Count);
    }

    [Fact]
    public async Task ReaderRefreshesEveryAcceptedLinkSetAndNeverExposesUnapprovedExpansion()
    {
        using var reader = await ConnectAsync();
        using var first = await AttachAsync(reader);
        _send = (_, _) => Response("<a href='/one'>First</a>" + new string('x', 4500) + "<a href='/two'>Second</a>", "text/html");
        var view = await ViewAsync(first, Navigate());
        var firstRef = Reference(view);
        using var denied = await AttachAsync(reader, (_, _) => Task.FromResult(false));
        var full = Browse("snapshot", new { full = true });
        Withheld(await denied.ExecuteAsync(full, TestToken));
        var proposed = JsonSerializer.Deserialize<JsonElement>(_reviews.Last().Details);
        Assert.Equal(2, proposed.GetProperty("links").GetArrayLength());
        Withheld(await first.ExecuteAsync(Click(Reference(proposed)), TestToken));
        Withheld(await first.ExecuteAsync(Click(Reference(proposed, 1)), TestToken));
        Assert.Single(_sent);
        _send = (_, _) => Response("Opened previous approved link");
        Assert.Equal("Opened previous approved link", Text(await ViewAsync(first, Click(firstRef))));
        Assert.Equal("/one", _sent.Last().AbsolutePath);
        var previous = await ViewAsync(first, Browse("back"));
        var expanded = await ViewAsync(first, full);
        Assert.NotEqual(Reference(previous), Reference(expanded));
        Assert.NotEqual(Reference(proposed, 1), Reference(expanded, 1));
        Withheld(await first.ExecuteAsync(Click(Reference(previous)), TestToken));
        var second = await ViewAsync(first, Scroll());
        Assert.NotEqual(Reference(expanded, 1), Reference(second));
        Withheld(await first.ExecuteAsync(Click(Reference(expanded, 1)), TestToken));
        await ViewAsync(first, Click(Reference(second)));
        Assert.Equal("/two", _sent.Last().AbsolutePath);
        Assert.Equal(3, _sent.Count);
    }

    [Fact]
    public async Task ReaderRejectsPrivateOrCredentialAddressesBeforeRequestOrReview()
    {
        using var reader = await ConnectAsync("""{"enabled":true,"browser_enabled":true,"allowed_domains":["docs.example.org"]}""");
        using var tools = await AttachAsync(reader);
        foreach (var address in new[] { "https://127.0.0.1/", "http://docs.example.org", "https://other.example.org",
                     "https://name@docs.example.org/", Url + "?next=api_key%3Ddemo", Url + "/" + Secret, Url + "?x=%0A" })
            Withheld(await tools.ExecuteAsync(Navigate(address), TestToken));
        foreach (var call in new[] { Browse("click"), Browse("fill"), Browse("type"), Browse("snapshot"),
                     new ToolCall("n", "browser_navigate", """{"url":false}"""),
                     new ToolCall("n", "browser_navigate", new string('x', 32_769)) })
            Withheld(await tools.ExecuteAsync(call, TestToken));
        Assert.Empty(_reviews);
        Assert.Empty(_prompts);
        Assert.Empty(_sent);
        Assert.Equal(0, reader.PageCount);
    }

    [Fact]
    public async Task ReaderFailureNeverIncludesAnAddressPageBodyOrHttpDiagnostic()
    {
        using var reader = await ConnectAsync();
        using var tools = await AttachAsync(reader);
        _send = (_, _) => Response("Earlier");
        await ViewAsync(tools, Navigate());
        foreach (var operation in new Func<Task<HttpResponseMessage>>[]
        {
            () => Response("<title>Just a moment...</title><body>Verify the page</body>", "text/html"),
            () => Response("Unsupported", "application/octet-stream"),
            () => Response(new string('a', 2_097_153)),
            () => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent(Secret) }),
            () => Redirect("https://127.0.0.1/private"),
            () => throw new HttpRequestException(Secret)
        })
        {
            _send = (_, _) => operation();
            Withheld(await tools.ExecuteAsync(Navigate(Url + "2"), TestToken));
            Assert.Equal(1, reader.PageCount);
        }
        Assert.Single(_reviews);
        Assert.Equal("Earlier", Text(await ViewAsync(tools, Browse("snapshot"))));
        Assert.Equal(7, _sent.Count);
    }
}
