using System.Net;
using System.Text;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed partial class ProviderCooldownTests
{
    private sealed class DelayedContent : HttpContent
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Throw { get; init; }

        internal DelayedContent(string media = "application/json") => Headers.ContentType = new(media);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        // Deliberately ignore cancellation until disposal. A slow error body must not hold up the CLI.
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Reading.TrySetResult();
            return Throw ? Task.FromException(new IOException(Secret)) : _release.Task;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Closed.TrySetResult();
                _release.TrySetResult();
            }
            base.Dispose(disposing);
        }
    }

    private static FallbackChatProvider NoSwitch(IChatProvider primary) =>
        new(primary, "fixture", [new(Chat, "https://secondary.test", "backup")],
            _ => throw new InvalidOperationException("Unexpected switch."),
            (_, _) => throw new InvalidOperationException("Unexpected request to switch."));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiagnosticReadIsBoundedAndPreservesTheHttpStatus(bool throws)
    {
        var content = new DelayedContent { Throw = throws };
        var response = Limit(throws ? null : "0.01", status: Busy);
        response.Content = content;
        await Rejected(response).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.True(content.Reading.Task.IsCompletedSuccessfully);
        Assert.True(content.Closed.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task CallerCancellationWinsEvenDuringADiagnosticRead()
    {
        using var wire = new ProviderFixture();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var content = new DelayedContent();
        wire.Add(new(Limited) { Content = content });
        var reply = NoSwitch(Client(wire, true)).CompleteAsync(Prompt, Tools, _ => { }, cancellationToken: stop.Token);
        await content.Reading.Task.WaitAsync(TimeSpan.FromSeconds(3), Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reply);
        Assert.Single(wire.Requests);
        Assert.True(content.Closed.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task CancellationDuringDelayPreventsBothRetryAndFallback()
    {
        using var wire = new ProviderFixture();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var content = new DelayedContent("text/plain");
        var response = Limit("5");
        response.Content = content;
        wire.Add(response);
        var reply = NoSwitch(Client(wire, true)).CompleteAsync(Prompt, Tools, _ => { }, cancellationToken: stop.Token);
        await content.Closed.Task.WaitAsync(TimeSpan.FromSeconds(3), Token);
        Assert.False(content.Reading.Task.IsCompleted);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reply);
        Assert.Single(wire.Requests);
    }

    [Theory]
    [InlineData("text/event-stream", Limited)]
    [InlineData("text/event-stream", HttpStatusCode.BadGateway)]
    [InlineData("text/event-stream", HttpStatusCode.GatewayTimeout)]
    [InlineData("application/x-ndjson", Busy)]
    [InlineData("application/json-seq", Limited)]
    public async Task RejectedStreamsCannotBeReadOrReplayed(string media, HttpStatusCode status)
    {
        using var wire = new ProviderFixture();
        var content = new DelayedContent(media);
        var response = Limit("0.01", status: status);
        response.Content = content;
        wire.Add(response);
        var client = NoSwitch(Client(wire, true));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.CompleteAsync(Prompt, Tools, _ => Assert.Fail("Unexpected output."), cancellationToken: Token));
        Assert.Equal(status, error.StatusCode);
        Assert.Single(wire.Requests);
        Assert.False(content.Reading.Task.IsCompleted);
        Assert.True(content.Closed.Task.IsCompletedSuccessfully);
        Assert.Equal(0, client.ActiveIndex);
    }

    [Theory]
    [InlineData(Limited)]
    [InlineData(Busy)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task SingleAttemptSettingsCannotBeBypassedByFallback(HttpStatusCode status)
    {
        using var wire = new ProviderFixture();
        wire.Add(Limit("0.01", status: status));
        var client = NoSwitch(Client(wire, false));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.CompleteAsync(Prompt, Tools, _ => { }, cancellationToken: Token));
        Assert.Equal(status, error.StatusCode);
        Assert.Single(wire.Requests);
        Assert.Equal(0, client.ActiveIndex);
    }

    [Fact]
    public async Task OverLimitWaitCanOnlySwitchWithFreshExplicitApproval()
    {
        using var wire = new ProviderFixture();
        wire.Add(Limit(milliseconds: "6200"));
        wire.AddJson(Reply(Chat));
        int approved = 0;
        var provider = new FallbackChatProvider(Client(wire, true), "fixture",
            [new(Chat, "https://secondary.test/v1", "backup")],
            route =>
            {
                Assert.Equal(1, approved);
                return wire.Provider(route.Kind, route.BaseUrl, route.Model);
            },
            (index, _) =>
            {
                Assert.Equal(0, index);
                Assert.Single(wire.Requests);
                approved++;
                return Task.FromResult(true);
            });
        var result = await provider.CompleteAsync(Prompt, Tools, _ => { }, cancellationToken: Token);
        Assert.Equal("All done", result.Content);
        Assert.Equal(2, wire.Requests.Count);
        Assert.Equal("secondary.test", wire.Requests[1].Url.Host);
        Assert.Equal(1, approved);
    }

    [Theory]
    [InlineData("""{"choices":[{"message":{"content":"private"}}]}""")]
    [InlineData("""{"type":"message_start","message":{}}""")]
    [InlineData("""{"usage":{"input_tokens":10,"output_tokens":5}}""")]
    [InlineData("""{"output":[{"type":"function_call"}]}""")]
    public async Task GenerationEvidenceCannotBecomeARetryOrAProviderSwitch(string json)
    {
        foreach (var header in new string?[] { null, "0.01", "30" })
        {
            using var wire = new ProviderFixture();
            wire.Add(Limit(header, json: json));
            var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
                NoSwitch(Client(wire, true)).CompleteAsync(Prompt, Tools, _ => { }, cancellationToken: Token));
            Assert.Equal(Limited, error.StatusCode);
            Assert.Single(wire.Requests);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task ErrorStreamsCannotTriggerTheCompatibilityRetry(HttpStatusCode status)
    {
        var response = Limit(status: status);
        response.Content = new StringContent("data: unsupported stream_options\n\n", Encoding.UTF8, "text/event-stream");
        await Rejected(response);
    }

    [Fact]
    public async Task AnOpenedSuccessStreamIsNeverRetriedOnARateLimitEvent()
    {
        using var wire = new ProviderFixture();
        wire.AddStream("""
            data: {"choices":[{"delta":{"content":"Hello"}}]}

            data: {"error":{"code":429,"retry_after":1,"message":"synthetic-private-value"}}

            """ + "\n");
        var text = new StringBuilder();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            NoSwitch(Client(wire, true)).CompleteAsync(Prompt, Tools, part => text.Append(part), cancellationToken: Token));
        Assert.Equal("Hello", text.ToString());
        Assert.DoesNotContain(Secret, error.ToString());
        Assert.Single(wire.Requests);
    }
}
