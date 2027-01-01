using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using Hermes.Documents;

namespace Hermes.Web.Tests;

public sealed partial class WebToolsTests
{
    private sealed class StreamingBytes(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private static JsonElement FirstPage(ToolResult result) => Data(result).GetProperty("results")[0];

    [Fact]
    public async Task HtmlExtractionReadsOnlyVisibleMainContentAndDoesNotFetchAssets()
    {
        using var tools = await OpenAsync();
        _send = (_, _) => Response("""
            <!doctype html>
            <title>Sample &amp; Guide</title>
            <nav>unrelated navigation</nav>
            <main>
              <h1>A guide</h1>
              <p>Read <a href="/reference">more</a> here.</p>
              <p>Public content &amp; notes.</p>
              <img src="data:image/png;base64,hiddenbase64" alt="chart">
              <a href="https://127.0.0.1/data">bad endpoint</a>
              <a href="/next?token=forbidden">secret URL</a>
              <p hidden>hidden content</p><p aria-hidden="true">hidden by aria</p>
              <script src="/other">secret script text</script>
              <iframe src="/frame">hidden frame</iframe>
              <form action="https://example.org/">hidden form</form>
              <p>password=inside-page</p>
              <footer>ignored footer</footer>
            </main>
            """, "text/html");
        var result = await tools.ExecuteAsync(Fetch(Url), TestToken);
        Assert.False(result.IsError, result.Content);
        var page = FirstPage(result);
        Assert.Equal("Sample & Guide", page.GetProperty("title").GetString());
        var content = page.GetProperty("content").GetString()!;
        Assert.Contains("# A guide", content);
        Assert.Contains("more (https://docs.example.org/reference)", content);
        Assert.Contains("Public content & notes.", content);
        Assert.Contains("[IMAGE: chart]", content);
        foreach (var excluded in new[] { "navigation", "hidden", "forbidden", "127.0.0.1", "script text", "inside-page", "ignored footer" })
            Assert.DoesNotContain(excluded, content);
        Assert.Single(_prompts);
        Assert.Single(_sent);
    }

    [Fact]
    public async Task MixedPagesKeepInputOrderAndInvalidTargetsAreNeverRequested()
    {
        using var tools = await OpenAsync(new
        {
            enabled = true, allowed_domains = new[] { "example.org" }, blocked_domains = new[] { "private.example.org" }
        });
        _send = (request, _) => Response(request.RequestUri!.AbsolutePath);
        var result = await tools.ExecuteAsync(Fetch(new { url = Url }, "https://private.example.org/data",
            new { href = "https://docs.example.org/new" }, 42, "https://notexample.org"), TestToken);
        Assert.False(result.IsError);
        var pages = Data(result).GetProperty("results");
        Assert.Equal(5, pages.GetArrayLength());
        Assert.Equal("/guide", pages[0].GetProperty("content").GetString());
        Assert.Contains("disallowed", pages[1].GetProperty("error").GetString());
        Assert.Equal("/new", pages[2].GetProperty("content").GetString());
        Assert.Contains("invalid", pages[3].GetProperty("error").GetString());
        Assert.Contains("disallowed", pages[4].GetProperty("error").GetString());
        Assert.Equal(2, _sent.Count);
        Assert.DoesNotContain("private", Assert.Single(_prompts).Details);
    }

    [Fact]
    public async Task RelativeRedirectsAndCrossOriginApprovalsAreHandledSeparately()
    {
        using var tools = await OpenAsync();
        _send = (request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/guide" => Redirect("/new"),
            "/new" => Redirect("https://cdn.example.org/final"),
            _ => Response("Final page")
        };
        _approve = request => !request.Description.Contains("redirect");
        var denied = await tools.ExecuteAsync(Fetch(Url), TestToken);
        Assert.True(denied.IsError);
        Assert.Contains("declined", denied.Content);
        Assert.Equal(2, _prompts.Count);
        Assert.Equal(2, _sent.Count);

        _approve = _ => true;
        var accepted = await tools.ExecuteAsync(Fetch(Url), TestToken);
        Assert.Equal("https://cdn.example.org/final", FirstPage(accepted).GetProperty("url").GetString());
        Assert.Contains("Final page", accepted.Content);
        Assert.Equal(4, _prompts.Count);
        Assert.Equal(5, _sent.Count);
    }

    [Theory]
    [InlineData("https://127.0.0.1/internal")]
    [InlineData("https://private.example.org/blocked")]
    [InlineData("https://example.org/?token=hidden")]
    [InlineData("http://docs.example.org/downgrade")]
    [InlineData("file:///data")]
    public async Task RedirectRechecksCredentialHostAndDomainPolicy(string target)
    {
        using var tools = await OpenAsync(new { enabled = true, blocked_domains = new[] { "private.example.org" } });
        _send = (_, _) => Redirect(target);
        var result = await tools.ExecuteAsync(Fetch(Url), TestToken);
        Assert.True(result.IsError);
        Assert.Contains("redirect", result.Content);
        Assert.DoesNotContain("hidden", result.Content);
        Assert.Single(_sent);
        Assert.Single(_prompts);
    }

    [Fact]
    public async Task RedirectLoopsAreBounded()
    {
        using var tools = await OpenAsync();
        _send = (_, _) => Redirect(Url);
        var result = await tools.ExecuteAsync(Fetch(Url), TestToken);
        Assert.True(result.IsError);
        Assert.Equal(5, _sent.Count);
    }

    [Theory]
    [InlineData(" ", "text/plain", "No readable")]
    [InlineData("<title>Just a moment...</title><body>Verify your browser</body>", "text/html", "human verification")]
    [InlineData("Checking your browser before accessing. Verify you are human.", "text/plain", "human verification")]
    [InlineData("invalid-binary", "application/octet-stream", "unsupported")]
    [InlineData("corrupt-pdf", "application/pdf", "unsupported")]
    public async Task UnreadableResponsesAreErrorsAndAreNeverCached(string body, string type, string expected)
    {
        using var tools = await OpenAsync();
        _send = (_, _) => Response(body, type);
        var result = await tools.ExecuteAsync(Fetch(Url), TestToken);
        Assert.True(result.IsError, result.Content);
        Assert.Contains(expected, result.Content);
        _send = (_, _) => Response("Real contents");
        Assert.Contains("Real contents", (await tools.ExecuteAsync(Fetch(Url), TestToken)).Content);
        Assert.Equal(2, _sent.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothAdvertisedAndStreamingOversizeResponsesAreRejected(bool streaming)
    {
        using var tools = await OpenAsync();
        var data = new byte[2_097_153];
        _send = (_, _) => Task.FromResult(new HttpResponseMessage
        {
            Content = streaming ? new StreamContent(new StreamingBytes(data)) : new ByteArrayContent(data)
        });
        var result = await tools.ExecuteAsync(Fetch(Url), TestToken);
        Assert.True(result.IsError);
        Assert.Contains("too large", result.Content);
    }

    [Fact]
    public async Task PdfUsesTheSameTextReaderAsUserAttachments()
    {
        using var tools = await OpenAsync();
        var data = PdfTextTests.Build("Web fixture", pages: 2);
        _send = (_, _) =>
        {
            var content = new ByteArrayContent(data);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            return Task.FromResult(new HttpResponseMessage { Content = content });
        };
        var result = await tools.ExecuteAsync(Fetch(Url), TestToken);
        Assert.False(result.IsError);
        Assert.Equal(PdfText.Extract(data, TestToken), FirstPage(result).GetProperty("content").GetString());
    }

    [Fact]
    public async Task TruncationOffersAPermissionCheckedContinuationAndKeepsBothEnds()
    {
        using var tools = await OpenAsync();
        var body = "opening" + new string('a', 2_500) + "middle" + new string('b', 1_000) + "ending";
        _send = (_, _) => Response(body);
        static ToolCall Read(int offset) => new("id", "web_extract", JsonSerializer.Serialize(new { urls = new[] { Url }, char_limit = 2000, offset }));
        var first = FirstPage(await tools.ExecuteAsync(Read(0), TestToken));
        Assert.True(first.GetProperty("truncated").GetBoolean());
        var excerpt = first.GetProperty("content").GetString()!;
        Assert.StartsWith("opening", excerpt);
        Assert.EndsWith("ending", excerpt);
        Assert.DoesNotContain("middle", excerpt);
        Assert.True(excerpt.Length <= 2000);
        var next = first.GetProperty("next_offset").GetInt32();
        var second = FirstPage(await tools.ExecuteAsync(Read(next), TestToken));
        Assert.Contains("middle", second.GetProperty("content").GetString());
        Assert.Equal(2, _prompts.Count);
        Assert.Single(_sent);
        _approve = _ => false;
        Assert.True((await tools.ExecuteAsync(Read(next), TestToken)).IsError);
        Assert.Equal(3, _prompts.Count);
        Assert.Single(_sent);
    }

    [Fact]
    public async Task AggregateResponseBudgetIncludesJsonEscapesAndUnicodeIsNeverSplit()
    {
        using var tools = await OpenAsync(new { enabled = true, extract_char_limit = 90_000 });
        _send = (_, _) => Response(string.Concat(Enumerable.Repeat("😀\"\\\n", 30_000)));
        var result = await tools.ExecuteAsync(Fetch(Url, Url, Url, Url, Url), TestToken);
        Assert.False(result.IsError, result.Content[..Math.Min(result.Content.Length, 200)]);
        Assert.InRange(result.Content.Length, 10_000, 100_000);
        Assert.DoesNotContain("\ufffd", result.Content);
        Assert.All(Data(result).GetProperty("results").EnumerateArray(), entry =>
            Assert.True(entry.GetProperty("truncated").GetBoolean()));
    }

    [Fact]
    public async Task CancellationIsNotConvertedIntoAnOrdinaryPageFailure()
    {
        using var tools = await OpenAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        _send = async (_, token) =>
        {
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.ExecuteAsync(Fetch(Url), cts.Token));
    }
}
