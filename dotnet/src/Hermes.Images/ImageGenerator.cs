using System.Net;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Images;

/// <summary>One profile's optional, operator-approved text-to-image tool and private gallery.</summary>
public sealed class ImageGenerator : IDisposable
{
    private const int MaxResponseBytes = 12 * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly ImageCache _cache;
    private readonly Func<string, string?> _readSecret;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _inFlight = new(1, 1);
    private volatile bool _disposed;

    public static ToolDefinition Definition { get; } = new("image_generate",
        "Generate one new image from a text prompt after operator approval. Editing, reference images and upscaling are unsupported. " +
        "The result provides a private gallery identifier. Do not fetch it as a URL.",
        """
        {"type":"object","properties":{
          "prompt":{"type":"string","minLength":1,"maxLength":32000,"description":"Complete visual description to send to the image provider."},
          "aspect_ratio":{"type":"string","enum":["landscape","portrait","square"],"default":"landscape"}
        },"required":["prompt"],"additionalProperties":false}
        """);

    public ImageGenerator(string profileHome) : this(profileHome, new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.None,
        MaxResponseDrainSize = 0,
        MaxResponseHeadersLength = 32,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(15)
    }) { }

    internal ImageGenerator(string profileHome, HttpMessageHandler handler, Func<string, string?>? readSecret = null,
        TimeProvider? clock = null)
    {
        _cache = new ImageCache(profileHome);
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _readSecret = readSecret ?? Environment.GetEnvironmentVariable;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Newest identifiers first. No remote request, file creation or image decoding.</summary>
    public IReadOnlyList<string> List(int limit = 64) => _cache.List(limit);

    public ChatAttachment Read(string image) => _cache.Read(image);

    /// <summary>Operator action only. The model cannot invoke this method. Returns false if already absent.</summary>
    public bool Delete(string image) => _cache.Delete(image);

    public async Task<ToolResult> ExecuteAsync(ImageOptions options, ToolCall call, ApprovalHandler? approve,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || approve == null)
            return Error("Image generation requires a live operator's approval.");
        try
        {
            options.Validate();
            var request = ImageRequest.Parse(call);
            _cache.CheckSpace();
            if (!await approve(request.Approval(options), cancellationToken).ConfigureAwait(false))
                return Error("The operator declined image generation. Do not retry.");
            await _inFlight.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                _cache.CheckSpace();
                var key = ResolveSecret(options, request);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(options.TimeoutSeconds), _clock);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
                var token = linked.Token;
                using var message = request.CreateMessage(options, key);
                using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return Error($"The image provider returned HTTP {(int)response.StatusCode}. No retry was made.");
                var data = await ReadImageAsync(response.Content, token).ConfigureAwait(false);
                var image = await _cache.SaveAsync(data, token).ConfigureAwait(false);
                // Only an identifier enters chat history. Do not forward the image to another provider.
                return new ToolResult(JsonSerializer.Serialize(new
                {
                    success = true, image, model = options.Model, provider = "openai", modality = "text",
                    aspect_ratio = request.Aspect, size = request.Size, quality = options.Quality,
                    width = data.Width, height = data.Height, media_type = "image/png", bytes = data.Png.Length
                }));
            }
            finally { _inFlight.Release(); }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return Error("The image request timed out or was interrupted. The provider may still charge for the request.");
        }
        catch (ImageRequestException ex) { return Error(ex.Message); }
        catch (HttpRequestException) { return Error("The image provider could not be reached. No retry was made."); }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or FormatException or NotSupportedException)
        {
            return Error("Invalid image data. Expected one inline PNG, JPEG or WebP within the configured limits.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Error("Could not read the response or safely store the image in this profile.");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return Error("Check the image provider settings, credential and request.");
        }
    }

    private string? ResolveSecret(ImageOptions options, ImageRequest request)
    {
        if (string.IsNullOrEmpty(options.KeyVariable)) return null;
        var key = _readSecret(options.KeyVariable);
        if (string.IsNullOrEmpty(key))
            throw new ImageRequestException("The selected image credential is unavailable. Check the configured environment variable.");
        if (key.Length > 8192 || key.Any(c => c is < '!' or > '~') || request.Prompt.Contains(key, StringComparison.Ordinal))
            throw new ImageRequestException("Check the image credential and remove credentials from the prompt.");
        return key;
    }

    private static async Task<ImagePayload> ReadImageAsync(HttpContent content, CancellationToken token)
    {
        var type = content.Headers.ContentType?.MediaType;
        if (type == null || !(type.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
            type.StartsWith("application/", StringComparison.OrdinalIgnoreCase) && type.EndsWith("+json", StringComparison.OrdinalIgnoreCase)) ||
            content.Headers.ContentEncoding.Count != 0 ||
            content.Headers.ContentLength > MaxResponseBytes)
            throw new InvalidDataException("Expected a bounded JSON response.");

        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[32 * 1024];
        while (await stream.ReadAsync(chunk, token).ConfigureAwait(false) is var length && length != 0)
        {
            if (buffer.Length + length > MaxResponseBytes)
                throw new InvalidDataException("Image response exceeds the limit.");
            buffer.Write(chunk, 0, length);
        }

        token.ThrowIfCancellationRequested();
        using var json = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length)),
            new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var items) ||
            items.ValueKind != JsonValueKind.Array || items.GetArrayLength() != 1 || items[0].ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Expected one result.");
        if (!items[0].TryGetProperty("b64_json", out var value) || value.ValueKind != JsonValueKind.String)
            throw new ImageRequestException("The image provider did not return inline data. Image links are never downloaded.");
        if (!value.TryGetBytesFromBase64(out var bytes))
            throw new InvalidDataException("Malformed image encoding.");
        return ImagePayload.Decode(bytes, token);
    }

    private static ToolResult Error(string message) => new(JsonSerializer.Serialize(new { success = false, error = message }), true);

    public void Dispose()
    {
        _disposed = true;
        _http.Dispose();
    }
}
