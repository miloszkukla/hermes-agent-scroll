using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Hermes.Speech;

/// <summary>File-based voice note transcription and speech export. No recording or playback.</summary>
public sealed class SpeechClient : IDisposable
{
    public const int MaxAudioBytes = 25 * 1024 * 1024;
    public const int MaxSynthesisBytes = 16 * 1024 * 1024;
    public const int MaxTranscriptBytes = 1024 * 1024;
    public static IReadOnlyList<string> SupportedExtensions => AudioContainer.Supported;

    private readonly HttpClient _http;
    private readonly Func<string, string?> _readSecret;
    private readonly TimeProvider _clock;

    public SpeechClient() : this(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(30)
    }) { }

    internal SpeechClient(HttpMessageHandler handler, Func<string, string?>? readSecret = null, TimeProvider? clock = null)
    {
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _readSecret = readSecret ?? Environment.GetEnvironmentVariable;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Reads from the current position. The caller retains ownership of source.</summary>
    public async Task<string> TranscribeAsync(SpeechOptions options, string fileName, Stream source,
        CancellationToken cancellationToken = default) =>
        (await TranscribeDetailedAsync(options, fileName, source, cancellationToken).ConfigureAwait(false)).Text;

    public Task<SpeechTranscript> TranscribeDetailedAsync(SpeechOptions options, string fileName, Stream source,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(options, false, async (key, token) =>
        {
            ArgumentNullException.ThrowIfNull(source);
            if (!source.CanRead) throw new ArgumentException("Choose a readable voice note.");
            string extension = AudioContainer.InputExtension(fileName);
            byte[] data = await ReadLimitedAsync(source, MaxAudioBytes, token).ConfigureAwait(false);
            try
            {
                var container = AudioContainer.ForUpload(extension, data);
                using var request = SpeechRequests.Transcribe(options, key, data, container);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                CheckStatus(response);
                string? type = response.Content.Headers.ContentType?.MediaType;
                bool plain = options.Provider == SpeechProvider.OpenAI &&
                    (type is null || type.Equals("text/plain", StringComparison.OrdinalIgnoreCase));
                var body = await ReadBodyAsync(response, MaxTranscriptBytes, token).ConfigureAwait(false);
                return TranscriptReader.Parse(body, plain);
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }, cancellationToken);

    /// <summary>Returns the observed audio container. A provider can return MP3 when asked for Opus.</summary>
    public Task<SpeechAudio> SynthesizeAsync(SpeechOptions options, string text, CancellationToken cancellationToken = default) =>
        ExecuteAsync(options, true, async (key, token) =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(text);
            if (text.Contains('\0') || text.EnumerateRunes().Take(options.MaxTextLength + 1).Count() > options.MaxTextLength)
                throw new ArgumentException($"Choose up to {options.MaxTextLength:N0} characters for this speech model.");
            string format = options.Codec;
            string id = Guid.NewGuid().ToString();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                using var request = SpeechRequests.Synthesize(options, key, text, format, id);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                // Only an explicit rejection of the requested codec can trigger the compatibility retry.
                if (options.Provider == SpeechProvider.OpenAI && format == "opus" &&
                    response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity &&
                    await RejectedFormatAsync(response, token).ConfigureAwait(false))
                {
                    format = "mp3";
                    continue;
                }
                CheckStatus(response);
                var type = response.Content.Headers.ContentType?.MediaType;
                if (type != null && !type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) &&
                    !type.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase) &&
                    !type.Equals("application/ogg", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The speech service returned a non-audio response.");
                byte[] result = await ReadBodyAsync(response, MaxSynthesisBytes, token).ConfigureAwait(false);
                return AudioContainer.ForExport(result);
            }
        }, cancellationToken);

    private async Task<T> ExecuteAsync<T>(SpeechOptions options, bool synthesis,
        Func<string?, CancellationToken, Task<T>> run, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(options);
        options.Validate(synthesis);
        string? key = null;
        if (!string.IsNullOrEmpty(options.KeyVariable))
        {
            key = _readSecret(options.KeyVariable)?.Trim();
            if (string.IsNullOrEmpty(key))
                throw new InvalidOperationException($"Set {options.KeyVariable} before using this speech provider.");
            if (key.Length > 8192 || key.Any(c => c is < '!' or > '~'))
                throw new InvalidOperationException("The speech provider key contains invalid characters.");
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(options.TimeoutSeconds), _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            var result = await run(key, linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("The speech request timed out.");
        }
        catch (HttpRequestException error)
        {
            // HTTP libraries can echo a URL or error body. Expose status only.
            string message = error.StatusCode is { } status
                ? $"The speech provider returned HTTP {(int)status}."
                : "Could not connect to the speech provider.";
            throw new HttpRequestException(message, null, error.StatusCode);
        }
    }

    private static void CheckStatus(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(null, null, response.StatusCode);
    }

    private static async Task<bool> RejectedFormatAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            byte[] bytes = await ReadBodyAsync(response, 64 * 1024, token).ConfigureAwait(false);
            string body = Encoding.UTF8.GetString(bytes).Trim();
            if (!body.StartsWith('{')) return body.Contains("response_format", StringComparison.OrdinalIgnoreCase);
            var failure = JsonElement.Parse(body, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
            // Some services echo the request body alongside an unrelated failure.
            foreach (string field in new[] { "error", "detail", "message", "errors" })
                if (failure.TryGetProperty(field, out var reason) &&
                    reason.GetRawText().Contains("response_format", StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
        catch (InvalidDataException) { return false; }
        catch (JsonException) { return false; }
    }

    private static async Task<byte[]> ReadBodyAsync(HttpResponseMessage response, int maximum, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > maximum) throw TooLarge(maximum);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return await ReadLimitedAsync(stream, maximum, token).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream stream, int maximum, CancellationToken token)
    {
        long size = stream.CanSeek ? stream.Length - stream.Position : 0;
        if (size > maximum) throw TooLarge(maximum);
        using var output = new MemoryStream((int)Math.Max(0, size));
        byte[] chunk = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int remaining = maximum - (int)output.Length;
                int count = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, remaining + 1)), token)
                    .ConfigureAwait(false);
                if (count == 0) break;
                if (count > remaining) throw TooLarge(maximum);
                output.Write(chunk, 0, count);
            }
            return output.Length == output.Capacity ? output.GetBuffer() : output.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(chunk, clearArray: true); }
    }

    private static InvalidDataException TooLarge(int maximum) =>
        new($"This speech request or response exceeds the {maximum / (1024 * 1024)} MiB limit.");

    public void Dispose() => _http.Dispose();
}
