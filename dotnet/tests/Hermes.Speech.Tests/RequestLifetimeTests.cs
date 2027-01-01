using System.Net;
using static Hermes.Speech.Tests.SpeechFixture;

namespace Hermes.Speech.Tests;

public sealed class RequestLifetimeTests
{
    [Fact]
    public async Task PreCancelledRequestDoesNotResolveCredentialsOrReadInput()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await lifetime.CancelAsync();
        using var source = new BlockingStream();
        using var client = Client((_, _) => throw new Exception("Unexpected dispatch."),
            _ => throw new Exception("Unexpected credential access."));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.TranscribeAsync(Stt, "note.wav", source, lifetime.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.SynthesizeAsync(Tts, "hello", lifetime.Token));
        Assert.False(source.Reading.Task.IsCompleted);
    }

    [Fact]
    public async Task CancellingAFileReadLeavesTheCallerStreamOpen()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var source = new BlockingStream();
        using var client = NoRequests();
        var operation = client.TranscribeAsync(Stt, "note.wav", source, lifetime.Token);
        await source.Reading.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await lifetime.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(lifetime.Token, error.CancellationToken);
        Assert.True(source.CanRead);
    }

    [Fact]
    public async Task CancellingWhileWaitingForHeadersReachesTheHandler()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = Client(async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Binary();
        });
        var operation = client.SynthesizeAsync(Tts, "hello", lifetime.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await lifetime.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(lifetime.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeadlineIncludesResponseBodyAndDistinguishesUserCancellation(bool timeout)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var source = Clip();
        using var stream = new BlockingStream();
        var clock = new TestClock();
        using var client = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(stream)
        }), clock: clock);
        var operation = client.TranscribeAsync(Stt, "note.wav", source, lifetime.Token);
        await stream.Reading.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(TimeSpan.FromSeconds(Stt.TimeoutSeconds), clock.Due);
        if (timeout)
        {
            clock.Expire();
            await Assert.ThrowsAsync<TimeoutException>(() => operation);
            Assert.False(lifetime.IsCancellationRequested);
        }
        else
        {
            await lifetime.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ResponseCapsApplyToHeadersAndUnboundedStreams(bool synthesis, bool lengthHeader)
    {
        int maximum = synthesis ? SpeechClient.MaxSynthesisBytes : SpeechClient.MaxTranscriptBytes;
        using var stream = new EndlessStream();
        using var source = Clip();
        using var client = Client((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            if (lengthHeader) response.Content.Headers.ContentLength = maximum + 1;
            return Task.FromResult(response);
        });
        if (synthesis)
            await Assert.ThrowsAsync<InvalidDataException>(() => client.SynthesizeAsync(Tts, "hello", Token));
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => client.TranscribeAsync(Stt, "note.wav", source, Token));
        Assert.Equal(lengthHeader ? 0L : maximum + 1L, stream.ReadCount);
    }

    private sealed class TestClock : TimeProvider
    {
        private Action? _expire;
        public TimeSpan Due { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime;
            _expire = () => callback(state);
            return new TimerStub();
        }

        public void Expire() => _expire!();

        private sealed class TimerStub : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
