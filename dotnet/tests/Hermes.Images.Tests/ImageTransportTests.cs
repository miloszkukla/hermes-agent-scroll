using System.Net;
using System.Net.Http.Headers;

namespace Hermes.Images.Tests;

public sealed class ImageTransportTests : ImageFixture
{
    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{malformed")]
    [InlineData("""{"data":[]}""")]
    [InlineData("""{"data":[{},{}]}""")]
    [InlineData("""{"data":[{"b64_json":true}]}""")]
    [InlineData("""{"data":[{"b64_json":"invalid"}]}""")]
    [InlineData("""{"data":[{"b64_json":"iVBORw0KGgo="}]}""")]
    [InlineData("""{"data":[{"b64_json":"R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw=="}]}""")]
    [InlineData("""{"data":[{"url":"https://other.invalid/private"}]}""")]
    [InlineData("""{"data":[{"url":"file:///private"}]}""")]
    [InlineData("""{"data":[{"b64_json":"a","b64_json":"b"}]}""")]
    public async Task InvalidResponsesNeverCauseFollowUpRequestsOrPartialFiles(string body)
    {
        var handler = new FixtureHandler((_, _) => Task.FromResult(Reply(body)));
        using var generator = Generator(handler);
        var result = await generator.ExecuteAsync(Options, Command(), Allow, Token);
        Assert.True(result.IsError);
        Assert.DoesNotContain("private", result.Content);
        Assert.Equal(1, handler.Calls);
        Assert.False(Directory.Exists(Home));
    }

    [Theory]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task HttpFailuresDoNotRetryFollowRedirectsOrReturnProviderData(HttpStatusCode status)
    {
        var handler = new FixtureHandler((_, _) =>
        {
            var response = Reply("untrusted diagnostic " + Key, status);
            response.Headers.Location = new Uri("https://other.example.invalid/private");
            return Task.FromResult(response);
        });
        using var generator = Generator(handler, _ => Key);
        var result = await generator.ExecuteAsync(Options with { KeyVariable = "FIXTURE_KEY" }, Command(), Allow, Token);
        Assert.True(result.IsError);
        Assert.Contains($"HTTP {(int)status}", result.Content);
        Assert.DoesNotContain(Key, result.Content);
        Assert.DoesNotContain("untrusted diagnostic", result.Content);
        Assert.DoesNotContain("other.example.invalid", result.Content);
        Assert.Equal(1, handler.Calls);
        Assert.False(Directory.Exists(Home));
    }

    [Fact]
    public async Task TransportExceptionsDoNotDiscloseRequestMetadata()
    {
        var handler = new FixtureHandler((_, _) => throw new HttpRequestException("private " + Key));
        using var generator = Generator(handler, _ => Key);
        var result = await generator.ExecuteAsync(Options with { KeyVariable = "FIXTURE_KEY" }, Command(), Allow, Token);
        Assert.True(result.IsError);
        Assert.DoesNotContain("private", result.Content);
        Assert.DoesNotContain(Key, result.Content);
        Assert.False(Directory.Exists(Home));
    }

    [Theory]
    [InlineData("type")]
    [InlineData("encoding")]
    [InlineData("declared")]
    [InlineData("streamed")]
    public async Task EnforcesTheTransportEnvelopeWithoutRelyingOnContentLength(string kind)
    {
        var stream = new OversizedStream();
        var handler = new FixtureHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(kind == "type" ? "text/html" : "application/json");
            if (kind == "encoding") response.Content.Headers.ContentEncoding.Add("gzip");
            if (kind == "declared") response.Content.Headers.ContentLength = 12 * 1024 * 1024 + 1;
            return Task.FromResult(response);
        });
        using var generator = Generator(handler);
        var result = await generator.ExecuteAsync(Options, Command(), Allow, Token);
        Assert.True(result.IsError);
        if (kind == "streamed")
            Assert.InRange(stream.Consumed, 12 * 1024 * 1024 + 1, 12 * 1024 * 1024 + 32 * 1024);
        else Assert.Equal(0, stream.Consumed);
        Assert.False(Directory.Exists(Home));
    }

    [Fact]
    public async Task AShortProviderImageOrTruncatedPngNeverReachesTheGallery()
    {
        var truncated = Convert.FromBase64String(Pixel)[..40];
        var handler = new FixtureHandler((_, _) => Task.FromResult(Success(Convert.ToBase64String(truncated))));
        using var generator = Generator(handler);
        Assert.True((await generator.ExecuteAsync(Options, Command(), Allow, Token)).IsError);
        Assert.Empty(generator.List());
    }

    [Fact]
    public async Task CancellingDuringApprovalStopsBeforeCredentialLookupOrTransport()
    {
        var credentials = 0;
        var handler = new FixtureHandler();
        using var generator = Generator(handler, _ => { credentials++; return Key; });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var result = generator.ExecuteAsync(Options with { KeyVariable = "FIXTURE_KEY" }, Command(), async (_, _) =>
        {
            await stop.CancelAsync();
            return true;
        }, stop.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result);
        Assert.Equal(0, credentials);
        Assert.Equal(0, handler.Calls);
        Assert.False(Directory.Exists(Home));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimeoutAndCancellationStopInFlightWorkWithoutWritingPartialImages(bool timeout)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FixtureHandler(async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Success();
        });
        using var generator = Generator(handler);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var result = generator.ExecuteAsync(Options with { TimeoutSeconds = timeout ? 1 : 30 }, Command(), Allow, stop.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        if (timeout)
        {
            var reply = await result.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.True(reply.IsError);
            Assert.Contains("timed out", reply.Content);
        }
        else
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result.WaitAsync(TimeSpan.FromSeconds(5), Token));
        }
        Assert.Equal(1, handler.Calls);
        Assert.False(Directory.Exists(Home));
    }

    private sealed class OversizedStream : Stream
    {
        public int Consumed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.True(Consumed <= 12 * 1024 * 1024, "The client continued reading past the limit.");
            buffer.Span.Fill((byte)' ');
            Consumed += buffer.Length;
            return ValueTask.FromResult(buffer.Length);
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
