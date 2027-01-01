using System.Net;
using System.Net.Sockets;
using System.Text;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed class FallbackTransportTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly ProviderOptions Primary = new(ProviderKind.ChatCompletions, "https://first.test/v1",
        "main", "primary-fixture-key");
    private static readonly ProviderOptions Secondary = new(ProviderKind.Anthropic, "https://second.test/v1",
        "backup", "secondary-fixture-key");

    [Fact]
    public async Task InternalRetriesPrecedeApprovalAndEveryRouteHasIndependentHeadersAndRequestShape()
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var rateLimited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        rateLimited.Headers.RetryAfter = new(TimeSpan.Zero);
        fixture.Add(rateLimited);
        fixture.AddJson("{}", HttpStatusCode.ServiceUnavailable);
        fixture.AddJson("{}", HttpStatusCode.BadGateway);
        fixture.AddJson(Reply(ProviderKind.Responses));
        var last = new ProviderOptions(ProviderKind.Responses, "https://third.test/api", "third");
        var approvals = new List<int>();
        var provider = new FallbackChatProvider(new HttpChatProvider(client, Primary), Primary.Model,
            [Secondary, last], options => new HttpChatProvider(client, options), (i, _) =>
            {
                approvals.Add(i);
                Assert.Equal(i + 2, fixture.Requests.Count);
                return Task.FromResult(true);
            });
        var reply = await provider.CompleteAsync(Prompt, Tools, _ => { }, cancellationToken: Token);

        Assert.Equal("All done", reply.Content);
        Assert.Equal([0, 1], approvals);
        Assert.Equal("third", provider.ActiveModel);
        Assert.Equal(4, fixture.Requests.Count);
        Assert.All(fixture.Requests.Take(2), request =>
        {
            Assert.Equal("https://first.test/v1/chat/completions", request.Url.AbsoluteUri);
            Assert.Equal("Bearer primary-fixture-key", request.Headers.Authorization?.ToString());
            Assert.False(request.Headers.Contains("x-api-key"));
            Assert.Equal("main", request.Body.GetProperty("model").GetString());
        });
        var second = fixture.Requests[2];
        Assert.Equal("https://second.test/v1/messages", second.Url.AbsoluteUri);
        Assert.Null(second.Headers.Authorization);
        Assert.Equal("secondary-fixture-key", Assert.Single(second.Headers.GetValues("x-api-key")));
        Assert.Equal("backup", second.Body.GetProperty("model").GetString());
        var third = fixture.Requests[3];
        Assert.Equal("https://third.test/api/responses", third.Url.AbsoluteUri);
        Assert.Null(third.Headers.Authorization);
        Assert.False(third.Headers.Contains("x-api-key"));
        Assert.False(third.Headers.Contains("anthropic-version"));
        Assert.True(third.Body.TryGetProperty("input", out _));
        Assert.All(fixture.Requests, request => Assert.DoesNotContain("fixture-key", request.Body.GetRawText()));
    }

    private sealed class BrokenStream(byte[] prefix) : MemoryStream(prefix)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == Length)
                throw new HttpRequestException("Post-acceptance read failure", null, HttpStatusCode.BadGateway);
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("""{"choices":[{"delta":{"reasoning":"private reasoning"}}]}""", "")]
    [InlineData("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"id","function":{"name":"read_file"}}]}}]}""", "")]
    [InlineData("""{"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":2}}""", "")]
    [InlineData("""{"choices":[{"delta":{"content":"partial"}}]}""", "partial")]
    public async Task SuccessfulHeadersCloseTheReplayWindowBeforeAnyStreamRead(string frame, string expected)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        string prefix = frame.Length == 0 ? "" : "data: " + frame + "\n\n";
        var content = new StreamContent(new BrokenStream(Encoding.UTF8.GetBytes(prefix)));
        content.Headers.ContentType = new("text/event-stream");
        fixture.Add(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        var provider = new FallbackChatProvider(new HttpChatProvider(client, Primary), Primary.Model, [Secondary],
            _ => throw new Xunit.Sdk.XunitException("An accepted stream cannot be sent elsewhere."),
            (_, _) => throw new Xunit.Sdk.XunitException("An accepted stream cannot switch."));
        var emitted = new StringBuilder();
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            provider.CompleteAsync(Prompt, Tools, s => emitted.Append(s), cancellationToken: Token));
        Assert.Equal(HttpStatusCode.BadGateway, error.StatusCode);
        Assert.Equal(expected, emitted.ToString());
        Assert.Single(fixture.Requests);
        Assert.Equal(0, provider.ActiveIndex);
    }

    [Fact]
    public async Task ActualLoopbackConnectionRefusalIsEligibleForFreshApproval()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var address = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        address.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var options = new ProviderOptions(ProviderKind.ChatCompletions, $"http://{address.LocalEndPoint}/v1", "offline");
        using var fixture = new ProviderFixture();
        fixture.AddJson(Reply(ProviderKind.Anthropic));
        var provider = new FallbackChatProvider(new HttpChatProvider(client, options), "offline", [Secondary],
            item => fixture.Provider(item.Kind), (index, _) => Task.FromResult(index == 0));
        var result = await provider.CompleteAsync(Prompt, [], _ => { }, cancellationToken: deadline.Token);
        Assert.Equal("All done", result.Content);
        Assert.Equal(1, provider.ActiveIndex);
        Assert.Single(fixture.Requests);
    }
}
