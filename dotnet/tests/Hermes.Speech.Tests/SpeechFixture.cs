using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Hermes.Speech.Tests;

/// <summary>In-memory requests only. Header-shaped byte strings contain no playable audio.</summary>
internal static class SpeechFixture
{
    internal const string Root = "https://speech.example.invalid/v1";
    internal const string KeyName = "FIXTURE_SPEECH_KEY";
    internal const string Key = "private-fixture-key";
    internal static readonly SpeechOptions Stt = new(Root, "whisper-1", KeyName);
    internal static readonly SpeechOptions Tts = new(Root, "fixture-tts", KeyName);
    internal static CancellationToken Token => TestContext.Current.CancellationToken;

    internal static SpeechClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        Func<string, string?>? credentials = null, TimeProvider? clock = null) =>
        new(new LocalHandler(send), credentials ?? (name => name == KeyName ? Key : null), clock);

    internal static SpeechClient NoRequests() =>
        Client((_, _) => throw new InvalidOperationException("Unexpected HTTP request."));

    internal static MemoryStream Clip(string marker = "RIFFxxxxWAVE") =>
        new(Encoding.ASCII.GetBytes(marker + "-fixture-marker-only"), writable: false);

    internal static HttpResponseMessage Text(string text, string type = "application/json", HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(text, Encoding.UTF8, type) };

    internal static HttpResponseMessage Binary(string marker = "ID3", string type = "audio/mpeg")
    {
        using var sample = Clip(marker);
        var content = new ByteArrayContent(sample.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return new(HttpStatusCode.OK) { Content = content };
    }

    internal static async Task<JsonElement> JsonAsync(HttpRequestMessage request, CancellationToken token) =>
        JsonElement.Parse(await request.Content!.ReadAsStringAsync(token));

    private sealed class LocalHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    internal class InputStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal sealed class BlockingStream : InputStream
    {
        internal TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reading.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    internal sealed class EndlessStream : InputStream
    {
        internal long ReadCount { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            buffer.Span.Fill(0x20);
            ReadCount += buffer.Length;
            return ValueTask.FromResult(buffer.Length);
        }
    }
}
