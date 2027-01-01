using System.Net;
using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Web.Tests;

public sealed partial class WebToolsTests
{
    [Fact]
    public async Task BrowserTurnsKeepSeparateHistoryAndCannotReuseEachOthersReferences()
    {
        using var left = await BrowserAsync();
        using var right = await BrowserAsync();
        _send = (_, _) => Response("<a href='/open'>Open</a>", "text/html");
        var first = await ViewAsync(left, Navigate());
        Assert.True((await right.ExecuteAsync(Browse("snapshot"), TestToken)).IsError);
        var other = await ViewAsync(right, Navigate());
        Assert.NotEqual(Reference(first), Reference(other));
        Assert.True((await left.ExecuteAsync(Click(Reference(other)), TestToken)).IsError);
        Assert.True((await right.ExecuteAsync(Click(Reference(first)), TestToken)).IsError);
        var reloaded = await ViewAsync(left, Navigate());
        Assert.NotEqual(Reference(first), Reference(reloaded));
        Assert.True((await left.ExecuteAsync(Click(Reference(first)), TestToken)).IsError);
        Assert.True((await right.ExecuteAsync(Browse("back"), TestToken)).IsError);
        Assert.Equal(3, _prompts.Count);
        Assert.Equal(3, _sent.Count);
        left.Dispose();
        Assert.False(left.HasTool("browser_snapshot"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => left.ExecuteAsync(Browse("snapshot"), TestToken));
        Assert.Equal(other.GetRawText(), (await ViewAsync(right, Browse("snapshot"))).GetRawText());
    }

    [Fact]
    public async Task BrowserAndExtractorNeverShareCachedRepresentationsOrLinkTables()
    {
        using var tools = await OpenAsync(new { enabled = true, browser_enabled = true });
        _send = (_, _) => Response("<nav>Menu</nav><main><a href='/open'>Open</a></main>", "text/html");
        var view = await ViewAsync(tools, Navigate());
        Assert.Contains("Menu", Text(view));
        var extracted = await tools.ExecuteAsync(Fetch(Url), TestToken);
        Assert.DoesNotContain("Menu", extracted.Content);
        Assert.DoesNotContain(Reference(view), extracted.Content);
        Assert.Contains("Open (https://docs.example.org/open)", extracted.Content);
        var again = await ViewAsync(tools, Navigate());
        Assert.NotEqual(Reference(view), Reference(again));
        Assert.Contains("Menu", Text(again));
        Assert.Equal(3, _sent.Count);
    }

    [Fact]
    public async Task BrowserScrollingNeverSplitsUnicodeOrLinkReferencesAndBackRestoresPosition()
    {
        using var tools = await BrowserAsync();
        var body = new string('A', 3999) + "📘" + new string('B', 3987) + "<a href='/next'>Continue</a>" + new string('C', 4001);
        _send = (request, _) => request.RequestUri!.AbsolutePath == "/guide"
            ? Response("<main>" + body + "</main>", "text/html") : Response("Next");
        var first = await ViewAsync(tools, Navigate());
        Assert.Equal(new string('A', 3999), Text(first));
        Assert.False(first.GetProperty("can_scroll_up").GetBoolean());
        Assert.True(first.GetProperty("can_scroll_down").GetBoolean());
        var expanded = await ViewAsync(tools, Browse("snapshot", new { full = true }));
        Assert.Equal(3, expanded.GetProperty("screens_shown").GetInt32());
        var reference = Reference(expanded);
        Assert.Contains($"[ref={reference}]", Text(expanded));
        var second = await ViewAsync(tools, Scroll());
        Assert.StartsWith("📘", Text(second));
        Assert.Empty(second.GetProperty("links").EnumerateArray());
        Assert.True((await tools.ExecuteAsync(Click(reference), TestToken)).IsError);
        var third = await ViewAsync(tools, Scroll());
        Assert.Equal(reference, Reference(third));
        Assert.Contains($"[ref={reference}]", Text(third));
        var fourth = await ViewAsync(tools, Scroll());
        Assert.False(fourth.GetProperty("can_scroll_down").GetBoolean());
        Assert.True(fourth.GetProperty("can_scroll_up").GetBoolean());
        Assert.Equal(body.Replace("<a href='/next'>Continue</a>", $"Continue [ref={reference}] "),
            Text(first) + Text(second) + Text(third) + Text(fourth));
        Assert.Equal(third.GetRawText(), (await ViewAsync(tools, Scroll("up"))).GetRawText());
        Assert.Equal("Next", Text(await ViewAsync(tools, Click(reference))));
        Assert.Equal(third.GetRawText(), (await ViewAsync(tools, Browse("back"))).GetRawText());
        Assert.Equal(2, _sent.Count);
    }

    [Fact]
    public async Task BrowserDenseLinksAndEscapedTextRemainBoundedAndReachable()
    {
        using var tools = await BrowserAsync();
        var page = new StringBuilder("<main>");
        for (var index = 0; index < 251; index++)
            page.Append("<a href='/").Append(new string('x', 350)).Append(index).Append("'>Chapter ").Append(index).Append("</a>");
        page.Append(string.Concat(Enumerable.Repeat("📖", 10_000))).Append("THE END</main>");
        _send = (_, _) => Response(page.ToString(), "text/html");
        var view = await ViewAsync(tools, Navigate());
        var references = new HashSet<string>();
        var steps = 0;
        while (true)
        {
            Assert.True(++steps < 50);
            var links = view.GetProperty("links").EnumerateArray().ToArray();
            Assert.InRange(links.Length, 0, 32);
            Assert.InRange(links.Sum(link => link.GetProperty("url").GetString()!.Length), 0, 6_000);
            foreach (var link in links)
            {
                var reference = link.GetProperty("ref").GetString()!;
                Assert.True(references.Add(reference));
                Assert.Contains($"[ref={reference}]", Text(view));
            }
            if (!view.GetProperty("can_scroll_down").GetBoolean())
                break;
            await ViewAsync(tools, Browse("snapshot", new { full = true }));
            view = await ViewAsync(tools, Scroll());
        }
        Assert.Equal(250, references.Count);
        Assert.EndsWith("THE END", Text(view));
        Assert.Single(_sent);
    }

    [Fact]
    public async Task BrowserHistoryEvictsOldPagesWithoutRefetchingThem()
    {
        using var tools = await BrowserAsync();
        _send = (request, _) => Response(request.RequestUri!.AbsolutePath);
        for (var index = 1; index <= 10; index++)
            await ViewAsync(tools, Navigate(Url + index));
        for (var index = 9; index >= 3; index--)
            Assert.Equal("/guide" + index, Text(await ViewAsync(tools, Browse("back"))));
        Assert.True((await tools.ExecuteAsync(Browse("back"), TestToken)).IsError);
        Assert.Equal(10, _sent.Count);
        Assert.Equal(17, _prompts.Count);
    }

    [Fact]
    public async Task BrowserDeclinesPreserveTheCurrentDocumentAndScroll()
    {
        using var tools = await BrowserAsync();
        _send = (_, _) => Response("<a href='/next'>Next</a>" + new string('a', 4500), "text/html");
        await ViewAsync(tools, Navigate());
        var before = await ViewAsync(tools, Navigate(Url + "2"));
        _approve = _ => false;
        foreach (var call in new[] { Navigate(), Click(Reference(before)), Scroll(), Browse("back"), Browse("snapshot") })
        {
            var result = await tools.ExecuteAsync(call, TestToken);
            Assert.True(result.IsError);
            Assert.Contains("declined", result.Content);
        }
        _approve = _ => true;
        Assert.Equal(before.GetRawText(), (await ViewAsync(tools, Browse("snapshot"))).GetRawText());
        Assert.Equal(2, _sent.Count);
        Assert.Equal(8, _prompts.Count);
    }

    [Fact]
    public async Task BrowserRedirectsNeedApprovalAndMustPassTheSamePublicHostPolicy()
    {
        using var tools = await BrowserAsync();
        _send = (request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/guide" => Response("<a href='/next'>Next</a>", "text/html"),
            "/next" => Redirect("https://cdn.example.org/path/final"),
            "/private" => Redirect("https://127.0.0.1/"),
            "/path/final" => Response("<a href='relative'>Moved</a>", "text/html"),
            _ => throw new InvalidOperationException("Unexpected request.")
        };
        var first = await ViewAsync(tools, Navigate());
        _approve = request => !request.Description.Contains("redirect");
        var click = Click(Reference(first));
        Assert.True((await tools.ExecuteAsync(click, TestToken)).IsError);
        Assert.Equal("browser_click", _prompts.Last().ToolName);
        Assert.Contains("https://cdn.example.org/path/final", _prompts.Last().Details);
        Assert.Equal(2, _sent.Count);
        Assert.True((await tools.ExecuteAsync(Navigate("https://docs.example.org/private"), TestToken)).IsError);
        Assert.Equal(3, _sent.Count);
        Assert.Equal(4, _prompts.Count);
        Assert.Equal(first.GetRawText(), (await ViewAsync(tools, Browse("snapshot"))).GetRawText());
        _approve = _ => true;
        var moved = await ViewAsync(tools, click);
        Assert.Equal("https://cdn.example.org/path/relative", moved.GetProperty("links")[0].GetProperty("url").GetString());
        Assert.Equal(5, _sent.Count);
    }

    [Fact]
    public async Task BrowserRejectsErrorsChallengesAndOversizedTransfersWithoutLosingHistory()
    {
        using var tools = await BrowserAsync();
        _send = (_, _) => Response("Original page");
        var first = await ViewAsync(tools, Navigate());
        foreach (var failure in new Func<Task<HttpResponseMessage>>[]
        {
            () => Response("<title>Just a moment...</title><body>Verify the page</body>", "text/html"),
            () => Response("Unsupported", "application/octet-stream"),
            () => Response(new string('a', 2_097_153)),
            () => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)),
            () => throw new HttpRequestException(Secret)
        })
        {
            _send = (_, _) => failure();
            var failed = await tools.ExecuteAsync(Navigate(Url + "2"), TestToken);
            Assert.True(failed.IsError);
            Assert.DoesNotContain(Secret, failed.Content);
            Assert.Equal(first.GetRawText(), (await ViewAsync(tools, Browse("snapshot"))).GetRawText());
            Assert.True((await tools.ExecuteAsync(Browse("back"), TestToken)).IsError);
        }
    }

    [Fact]
    public async Task BrowserParallelClicksCannotApplyAnOldReferenceToANewerPage()
    {
        using var tools = await BrowserAsync();
        _send = (_, _) => Response("<a href='/next'>Continue</a>", "text/html");
        var first = await ViewAsync(tools, Navigate());
        var click = Click(Reference(first));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _send = async (_, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return await Response("<a href='/unexpected'>Different action</a>", "text/html");
        };
        var initial = ViewAsync(tools, click);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestToken);
        var second = tools.ExecuteAsync(click, TestToken);
        release.SetResult();
        var next = await initial;
        Assert.NotEqual(Reference(first), Reference(next));
        Assert.True((await second).IsError);
        Assert.Equal(2, _prompts.Count);
        Assert.Equal(2, _sent.Count);
        Assert.Equal("/next", _sent.Last().AbsolutePath);
    }

    [Fact]
    public async Task BrowserCancelledNavigationReleasesTheGateWithoutPublishingAPartialResult()
    {
        using var tools = await BrowserAsync();
        _send = (_, _) => Response("Original page");
        var first = await ViewAsync(tools, Navigate());
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _send = async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage();
        };
        var pending = tools.ExecuteAsync(Navigate(Url + "2"), cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestToken);
        var queued = ViewAsync(tools, Browse("snapshot"));
        Assert.False(queued.IsCompleted);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(first.GetRawText(), (await queued.WaitAsync(TimeSpan.FromSeconds(10), TestToken)).GetRawText());
        Assert.Equal(2, _sent.Count);
        Assert.Equal(3, _prompts.Count);
    }
}
