using System.Net;
using System.Net.Sockets;
using System.Text;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed class AccountedTransportTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static HttpChatProvider Provider(HttpClient client, ProviderKind kind, string url = "http://127.0.0.1/v1") =>
        new(client, new(kind, url, "fixture") { AllowRequestRetries = false });

    private static string Event(string frame) => "data: " + frame + "\n\n";

    // Every prefix includes 13 input tokens (3 cached) and 2 output tokens.
    private static string Start(ProviderKind kind) => kind switch
    {
        ProviderKind.ChatCompletions => Event("""
            {"choices":[{"index":0,"delta":{"content":"shown"},"usage":{"prompt_tokens":13,"completion_tokens":2,"cached_tokens":3}}]}
            """),
        ProviderKind.Responses =>
            Event("""{"type":"response.in_progress","response":{"usage":{"input_tokens":13,"output_tokens":2,"input_tokens_details":{"cached_tokens":3}}}}""") +
            Event("""{"type":"response.output_text.delta","output_index":0,"content_index":0,"delta":"shown"}"""),
        ProviderKind.Anthropic =>
            Event("""{"type":"message_start","message":{"usage":{"input_tokens":8,"cache_read_input_tokens":3,"cache_creation_input_tokens":2,"output_tokens":2}}}""") +
            Event("""{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"shown"}}"""),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string End(ProviderKind kind) => kind switch
    {
        ProviderKind.ChatCompletions =>
            Event("""{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""") +
            Event("""{"choices":[],"usage":{"prompt_tokens":13,"completion_tokens":5,"cached_tokens":3}}""") + Event("[DONE]"),
        ProviderKind.Responses => Event("""
            {"type":"response.completed","usage":{"input_tokens":99},"response":{"status":"completed","usage":{"input_tokens":13,"output_tokens":5,"input_tokens_details":{"cached_tokens":3}}}}
            """),
        ProviderKind.Anthropic =>
            Event("""{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":5}}""") +
            Event("""{"type":"message_stop"}"""),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    [Theory]
    [InlineData(ProviderKind.ChatCompletions, "", "/v1/chat/completions")]
    [InlineData(ProviderKind.Responses, "/custom%20path/v2/", "/custom%20path/v2/responses")]
    [InlineData(ProviderKind.Anthropic, "/gateway/v1/messages/", "/gateway/v1/messages")]
    public async Task ReviewingTheGenerationUriMatchesTheExactPostWithoutAnyNetworkProbe(ProviderKind kind,
        string path, string expected)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        const string origin = "http://127.0.0.1:8082";
        var options = new ProviderOptions(kind, origin + path, "fixture") { AllowRequestRetries = false };
        var reviewed = HttpChatProvider.GenerationEndpoint(options);
        Assert.Equal(origin + expected, reviewed.AbsoluteUri);
        Assert.Empty(fixture.Requests);
        fixture.AddJson(Reply(kind));
        var provider = new HttpChatProvider(client, options);
        await provider.CompleteAccountedAsync(Prompt, _ => { }, _ => throw new InvalidOperationException(), Token);
        Assert.Equal(reviewed.AbsoluteUri, Assert.Single(fixture.Requests).Url.AbsoluteUri);
    }

    [Theory]
    [InlineData(ProviderKind.ChatCompletions)]
    [InlineData(ProviderKind.Responses)]
    [InlineData(ProviderKind.Anthropic)]
    public async Task SingleAttemptUsesOneFinalSnapshotAndNeverOffersTools(ProviderKind kind)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        fixture.AddStream(Start(kind) + End(kind));
        var usage = new List<TokenUsage>();
        var result = await Provider(client, kind).CompleteAccountedAsync(Prompt, _ => { }, usage.Add, Token);
        Assert.Equal("shown", result.Content);
        Assert.Equal(new TokenUsage(13, 5, 3), Assert.Single(usage));
        var request = Assert.Single(fixture.Requests);
        Assert.True(request.Url.IsLoopback);
        Assert.False(request.Body.TryGetProperty("tools", out _));
    }

    [Theory]
    [InlineData(ProviderKind.ChatCompletions)]
    [InlineData(ProviderKind.Responses)]
    [InlineData(ProviderKind.Anthropic)]
    public async Task MissingTerminatorMalformedEventAndTextFailurePreserveTheLatestKnownUsage(ProviderKind kind)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var provider = Provider(client, kind);
        var usage = new List<TokenUsage>();
        foreach (string suffix in new[] { "", Event("{"), Event("""{"error":{"message":"private response"}}""") })
        {
            fixture.AddStream(Start(kind) + suffix);
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                provider.CompleteAccountedAsync(Prompt, _ => { }, usage.Add, Token));
            Assert.DoesNotContain("private response", error.Message);
            Assert.Equal(new TokenUsage(13, 2, 3), Assert.Single(usage));
            usage.Clear();
        }
        fixture.AddStream(Start(kind) + End(kind));
        var failure = new InvalidOperationException("text rejected");
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.CompleteAccountedAsync(Prompt, _ => throw failure, usage.Add, Token)));
        Assert.Equal(new TokenUsage(13, 2, 3), Assert.Single(usage));
        Assert.Equal(4, fixture.Requests.Count);
    }

    [Theory]
    [InlineData(ProviderKind.ChatCompletions, """{"error":{"message":"failed"},"usage":{"prompt_tokens":13,"completion_tokens":8,"cached_tokens":3}}""")]
    [InlineData(ProviderKind.Responses, """{"type":"response.failed","response":{"usage":{"input_tokens":13,"output_tokens":8,"input_tokens_details":{"cached_tokens":3}}}}""")]
    [InlineData(ProviderKind.Anthropic, """{"type":"error","error":{"type":"overloaded_error"},"usage":{"output_tokens":8}}""")]
    public async Task ErrorEventCanContainTheLastValidReport(ProviderKind kind, string error)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        fixture.AddStream(Start(kind) + Event(error));
        var usage = new List<TokenUsage>();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Provider(client, kind).CompleteAccountedAsync(Prompt, _ => { }, usage.Add, Token));
        Assert.Equal(new TokenUsage(13, 8, 3), Assert.Single(usage));
        Assert.Single(fixture.Requests);
    }

    [Theory]
    [InlineData(ProviderKind.ChatCompletions)]
    [InlineData(ProviderKind.Responses)]
    [InlineData(ProviderKind.Anthropic)]
    public async Task CancellingAnIdleLoopbackStreamSettlesAlreadyReceivedCountsBeforeTheTaskEnds(ProviderKind kind)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var client = HttpChatProvider.CreateClient();
        var provider = Provider(client, kind, $"http://{server.LocalEndpoint}/v1");
        var shown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var usage = new List<TokenUsage>();

        var pending = provider.CompleteAccountedAsync(Prompt, text => shown.TrySetResult(text), usage.Add, turn.Token);
        using var peer = await server.AcceptTcpClientAsync(deadline.Token);
        using var stream = peer.GetStream();
        await HttpTransportTests.ReadRequestAsync(stream, deadline.Token);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n" + Start(kind)), deadline.Token);
        Assert.Equal("shown", await shown.Task.WaitAsync(deadline.Token));
        Assert.Empty(usage);

        // A second call on the same transport can settle while the first is idle.
        // Its final token count must never overwrite the cancelled call's prefix.
        var siblingUsage = new List<TokenUsage>();
        var sibling = provider.CompleteAccountedAsync(Prompt, _ => { }, siblingUsage.Add, deadline.Token);
        using (var other = await server.AcceptTcpClientAsync(deadline.Token))
        using (var wire = other.GetStream())
        {
            await HttpTransportTests.ReadRequestAsync(wire, deadline.Token);
            await wire.WriteAsync(Encoding.UTF8.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n" + Start(kind) + End(kind)), deadline.Token);
        }
        Assert.Equal("shown", (await sibling.WaitAsync(deadline.Token)).Content);
        Assert.Equal(new TokenUsage(13, 5, 3), Assert.Single(siblingUsage));
        Assert.Empty(usage);
        turn.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(deadline.Token));
        Assert.False(deadline.IsCancellationRequested);
        Assert.Equal(new TokenUsage(13, 2, 3), Assert.Single(usage));
        Assert.False(server.Pending());
    }

    [Fact]
    public async Task UsageCallbackFailureOrCancellationCannotCauseASecondCharge()
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        const ProviderKind kind = ProviderKind.ChatCompletions;
        var provider = Provider(client, kind);
        int charges = 0;
        var callbackError = new InvalidOperationException("after accounting");
        void Charge(TokenUsage usage)
        {
            charges++;
            throw callbackError;
        }

        fixture.AddStream(Start(kind) + End(kind));
        Assert.Same(callbackError, await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.CompleteAccountedAsync(Prompt, _ => { }, Charge, Token)));
        Assert.Equal(1, charges);

        fixture.AddStream(Start(kind));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            provider.CompleteAccountedAsync(Prompt, _ => { }, Charge, Token));
        Assert.Equal(2, charges);

        using var during = CancellationTokenSource.CreateLinkedTokenSource(Token);
        fixture.AddStream(Start(kind) + End(kind));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.CompleteAccountedAsync(Prompt, _ => during.Cancel(), Charge, during.Token));
        Assert.Equal(3, charges);

        using var after = CancellationTokenSource.CreateLinkedTokenSource(Token);
        fixture.AddStream(Start(kind) + End(kind));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.CompleteAccountedAsync(Prompt, _ => { }, _ => { charges++; after.Cancel(); }, after.Token));
        Assert.Equal(4, charges);
        Assert.Equal(4, fixture.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task RejectionsNeverReplayEvenWhenTheProviderSuggestsRetryOrRejectsStreamOptions(HttpStatusCode status)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var provider = Provider(client, ProviderKind.ChatCompletions);
        var usage = new List<TokenUsage>();
        fixture.AddJson("""{"error":{"message":"unsupported stream_options","retry_after":0}}""", status);
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            provider.CompleteAccountedAsync(Prompt, _ => { }, usage.Add, Token));
        Assert.Equal(status, failure.StatusCode);
        Assert.Empty(usage);
        Assert.Single(fixture.Requests);

        fixture.AddJson("""{"error":{"message":"private failure"},"usage":{"prompt_tokens":8,"completion_tokens":4}}""", status);
        failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            provider.CompleteAccountedAsync(Prompt, _ => { }, usage.Add, Token));
        Assert.Equal(status, failure.StatusCode);
        Assert.DoesNotContain("private failure", failure.Message);
        Assert.Equal(new TokenUsage(8, 4), Assert.Single(usage));
        Assert.Equal(2, fixture.Requests.Count);
    }

    [Fact]
    public async Task RejectedEventStreamSuppliesOnlyBoundedCountsAndNeverText()
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var provider = Provider(client, ProviderKind.Anthropic);
        var text = new List<string>();
        var usage = new List<TokenUsage>();
        var stream = Start(ProviderKind.Anthropic) + Event("""{"type":"error","usage":{"output_tokens":4}}""");
        foreach (var suffix in new[] { "", new string(' ', 16 * 1024) })
        {
            fixture.Add(new(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent(stream + suffix, Encoding.UTF8, "text/event-stream")
            });
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                provider.CompleteAccountedAsync(Prompt, text.Add, usage.Add, Token));
        }
        Assert.Empty(text);
        Assert.Equal(new TokenUsage(13, 4, 3), Assert.Single(usage));
        Assert.Equal(2, fixture.Requests.Count);
    }

    [Fact]
    public async Task APreCancelledOrRetryEnabledRequestNeverStarts()
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var usage = new List<TokenUsage>();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Provider(ProviderKind.ChatCompletions, "http://127.0.0.1/v1").CompleteAccountedAsync(Prompt, _ => { }, usage.Add, Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Provider(client, ProviderKind.Responses).CompleteAccountedAsync(Prompt, _ => { }, usage.Add, new CancellationToken(true)));
        Assert.Empty(usage);
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task OrdinaryCallsStillIgnoreInterimOrFailedReportsAndBadSnapshotsDoNotInventUsage()
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        const ProviderKind kind = ProviderKind.Responses;
        var provider = Provider(client, kind);
        var usage = new List<TokenUsage>();
        fixture.AddStream(Start(kind) + Event("""{"type":"response.completed","response":{"status":"completed"}}"""));
        Assert.Equal("shown", (await provider.CompleteAsync(Prompt, [], _ => { }, usage.Add, Token)).Content);
        fixture.AddStream(Start(kind) + Event("{"));
        await Assert.ThrowsAsync<InvalidDataException>(() => provider.CompleteAsync(Prompt, [], _ => { }, usage.Add, Token));
        fixture.AddJson("""{"error":{},"usage":{"input_tokens":-1,"output_tokens":44}}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => provider.CompleteAccountedAsync(Prompt, _ => { }, usage.Add, Token));
        Assert.Empty(usage);
    }
}
