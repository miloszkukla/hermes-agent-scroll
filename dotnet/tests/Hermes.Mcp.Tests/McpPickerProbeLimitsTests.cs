using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Hermes.Mcp.Tests;

public sealed partial class McpTests
{
    [Theory]
    [InlineData(96, false)]
    [InlineData(94, true)]
    public async Task McpPickerProbeAcceptsExactlyTheEligibleLimit(int count, bool prompts)
    {
        await using var peer = new ProbePeer
        {
            Capabilities = new { tools = new { }, prompts = new { } },
            Page = n => new
            {
                tools = Enumerable.Range(0, 96).Select(i => ProbeTool("op" + ((n - 1) * 96 + i))),
                nextCursor = n < 16 ? $"cursor_{n}" : null
            }
        };
        await peer.StartAsync(TestToken);
        var include = Enumerable.Range(0, count - 1).Select(n => "op" + n).Append("op1535")
            .Append("list_prompts").Append("get_prompt").ToArray();
        var result = await Probe(peer.Profile(new { include, prompts }));
        Assert.NotNull(result);
        Assert.Equal(96, result.Tools.Count);
        Assert.Equal(16, peer.Cursors.Count);
        Assert.Equal("op1535", result.Tools[count - 1].Name);
        Assert.All(result.Tools, info => Assert.True(info.Selected));
    }

    [Theory]
    [InlineData(97, false)]
    [InlineData(95, true)]
    [InlineData(96, true)]
    public async Task McpPickerProbeNeverTruncatesAnOtherwiseEligibleList(int count, bool prompts)
    {
        await using var peer = new ProbePeer
        {
            Capabilities = new { tools = new { }, prompts = new { } },
            Page = _ => new { tools = Enumerable.Range(0, count).Select(i => ProbeTool("op" + i)) }
        };
        await peer.StartAsync(TestToken);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Probe(peer.Profile(new { prompts, selected = new[] { "op1" } })));
        Assert.Contains("96", failure.Message);
        Assert.Single(peer.Cursors);
    }

    [Theory]
    [InlineData("repeat", 2)]
    [InlineData("loop", 3)]
    [InlineData("pages", 16)]
    [InlineData("size", 1)]
    [InlineData("blank", 1)]
    [InlineData("control", 1)]
    public async Task McpPickerProbeRejectsMalformedPaginationInsteadOfReturningAPrefix(string scenario, int pages)
    {
        await using var peer = new ProbePeer
        {
            Page = n => new
            {
                tools = new[] { ProbeTool("available" + n) },
                nextCursor = scenario switch
                {
                    "repeat" => Secret,
                    "loop" => n == 2 ? "two" : Secret,
                    "pages" => "next" + n,
                    "size" => new string('é', 513),
                    "blank" => " ",
                    "control" => "cursor\n",
                    _ => throw new InvalidOperationException()
                }
            }
        };
        await peer.StartAsync(TestToken);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Probe(peer.Profile()));
        Assert.Contains("bounded", failure.Message);
        Assert.DoesNotContain(Secret, failure.ToString());
        Assert.Equal(pages, peer.Cursors.Count);
    }

    [Theory]
    [InlineData("count")]
    [InlineData("total")]
    [InlineData("nodes")]
    [InlineData("depth")]
    [InlineData("missing")]
    [InlineData("shape")]
    public async Task McpPickerProbeBoundsAllPagesAndMetadataEvenWhenExcluded(string problem)
    {
        object deep = Secret;
        for (int i = 0; i < 34; i++) deep = new { child = deep };
        var first = ProbeTool("visible");
        await using var peer = new ProbePeer
        {
            Page = n => problem switch
            {
                "count" => new
                {
                    tools = Enumerable.Range(0, 769).Select(i => ProbeTool("other" + i)),
                    nextCursor = n == 1 ? "next" : null
                },
                "total" => new
                {
                    tools = new[] { first },
                    unrelated = new string('t', 2 * 1024 * 1024),
                    nextCursor = n == 1 ? "next" : null
                },
                "nodes" => new { tools = new[] { first }, extra = new int[65_536] },
                "depth" => new { tools = new[] { first }, extra = deep },
                "missing" => new { nextCursor = (string?)null, hint = Secret },
                "shape" => new { tools = new { name = Secret } },
                _ => throw new InvalidOperationException()
            }
        };
        await peer.StartAsync(TestToken);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Probe(peer.Profile(new { include = "visible" })));
        Assert.DoesNotContain(Secret, failure.ToString());
        Assert.DoesNotContain(peer.Url, failure.ToString());
        Assert.Null(failure.InnerException);
        Assert.Equal(problem is "count" or "total" ? 2 : 1, peer.Cursors.Count);
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("fallback")]
    [InlineData("denied")]
    [InlineData("invalid")]
    [InlineData("timeout")]
    public async Task McpPickerProbeNoRedirectOrHandshakeReplayOnFailure(string scenario)
    {
        await using var app = Loopback();
        ConcurrentQueue<string> requests = new();
        app.MapPost("/test", async context =>
        {
            var ct = context.RequestAborted;
            var req = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: ct);
            requests.Enqueue(req.GetProperty("method").GetString()!);
            switch (scenario)
            {
                case "redirect":
                    context.Response.Redirect("/other", permanent: false, preserveMethod: true);
                    break;
                case "fallback":
                    await context.Response.WriteAsJsonAsync(new
                    {
                        jsonrpc = "2.0", id = req.GetProperty("id"),
                        error = new { code = -32601, message = Secret }
                    }, ct);
                    break;
                case "denied":
                    context.Response.StatusCode = 401;
                    await context.Response.WriteAsync(Secret, ct);
                    break;
                case "invalid":
                    await context.Response.WriteAsJsonAsync(new { jsonrpc = "2.0", id = -8, result = Secret }, ct);
                    break;
                case "timeout":
                    await Task.Delay(TimeSpan.FromSeconds(15), ct);
                    break;
            }
        });
        app.MapPost("/other", () => requests.Enqueue("redirected"));
        await app.StartAsync(TestToken);
        var url = app.Urls.Single() + "/test";
        var json = ProbeProfile(new { url, connect_timeout = scenario == "timeout" ? 2 : 5 });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Probe(json).WaitAsync(TimeSpan.FromSeconds(12), TestToken));
        Assert.DoesNotContain(Secret, error.ToString());
        Assert.DoesNotContain(url, error.ToString());
        Assert.Null(error.InnerException);
        Assert.Equal(["initialize"], requests);
        Assert.Single(_approvals);
        await app.StopAsync(TestToken);
    }
}
