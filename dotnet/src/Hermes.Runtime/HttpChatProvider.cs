using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Runtime;

/// <summary>Stateless provider transport. The host owns and reuses the supplied client.</summary>
public sealed partial class HttpChatProvider : IChatProvider
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);
    private readonly HttpClient _client;
    private readonly ProviderOptions _options;
    private readonly Uri _endpoint;
    private readonly Uri _models;
    private volatile bool _omitStreamOptions;
    internal bool AllowsRequestRetries => _options.AllowRequestRetries && _options.FastWindow == null;

    public HttpChatProvider(HttpClient client, ProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);
        (_endpoint, _models) = Endpoints(options);
        _client = client;
        _options = options;
    }

    /// <summary>Resolve the exact generation URI for an operator review without sending anything.</summary>
    public static Uri GenerationEndpoint(ProviderOptions options) => Endpoints(options).Generation;

    private static (Uri Generation, Uri Models) Endpoints(ProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.FastWindow is { } window && !FastModeWindow.Supports(options, window.Mode))
            throw new ArgumentException("The selected speed is unavailable on this provider, endpoint or model.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxOutputTokens);
        if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var address) ||
            address.Scheme is not ("http" or "https") || address.UserInfo.Length != 0 || address.Fragment.Length != 0)
            throw new ArgumentException("Enter an HTTP or HTTPS provider URL without embedded credentials or fragments.");
        if (address.Scheme == "http" && !address.IsLoopback && !string.IsNullOrWhiteSpace(options.ApiKey))
            throw new ArgumentException("Use HTTPS before sending credentials to a remote endpoint.");

        if (options.ApiKey?.Trim().Any(c => c < 33 || c > 126) == true)
            throw new ArgumentException("The provider key contains invalid characters.");

        string suffix = options.Kind switch
        {
            ProviderKind.ChatCompletions => "/chat/completions",
            ProviderKind.Responses => "/responses",
            ProviderKind.Anthropic => "/messages",
            _ => throw new ArgumentOutOfRangeException(nameof(options))
        };
        string path = address.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            path = path[..^suffix.Length];
        else if (path.Length == 0)
            path = "/v1";
        return (new UriBuilder(address) { Path = path + suffix }.Uri, new UriBuilder(address) { Path = path + "/models" }.Uri);
    }

    public static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(30)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public Task<ChatMessage> CompleteAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        Action<string> onText,
        Action<TokenUsage>? onUsage = null,
        CancellationToken cancellationToken = default) =>
        CompleteObservedAsync(messages, tools, onText, onUsage, cancellationToken, null);

    /// <summary>
    /// Make one tool-free request. Report known usage once, even if the request
    /// fails or is cancelled. The caller must disable automatic request retries.
    /// </summary>
    public async Task<ChatMessage> CompleteAccountedAsync(
        IReadOnlyList<ChatMessage> messages,
        Action<string> onText,
        Action<TokenUsage> onUsage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onText);
        ArgumentNullException.ThrowIfNull(onUsage);
        cancellationToken.ThrowIfCancellationRequested();
        if (AllowsRequestRetries)
            throw new InvalidOperationException("Disable automatic retries before making an accounted request.");

        var usage = new ProviderUsage(_options.Kind);
        ChatMessage reply;
        try
        {
            reply = await CompleteObservedAsync(messages, [], onText, null, cancellationToken, null,
                accounting: usage).ConfigureAwait(false);
        }
        catch
        {
            usage.Report(onUsage, failed: true);
            throw;
        }
        usage.Report(onUsage);
        cancellationToken.ThrowIfCancellationRequested();
        return reply;
    }

    internal async Task<ChatMessage> CompleteObservedAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        Action<string> onText,
        Action<TokenUsage>? onUsage,
        CancellationToken cancellationToken,
        Action? responseStarted,
        ToolReplay? replay = null,
        ProviderUsage? accounting = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(_options.Model);
        var rows = Hermes.Context.ContextCompressor.Normalize(messages);
        var capture = replay?.Prepare(this, _options, rows, tools);
        var body = ProviderRequest.Create(_options, rows, tools, replay);
        if (_omitStreamOptions)
            body.Remove("stream_options");
        // CompleteAccountedAsync owns its callback. Otherwise settle an explicitly tiered
        // generation here, including when a stream, caller or decoder fails before Finish.
        var meter = _options.FastWindow != null && accounting == null ? new ProviderUsage(_options.Kind) : null;
        accounting ??= meter;
        var decoder = new ProviderResponse(_options.Kind, onText, capture, accounting);
        bool completed = false;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idle.CancelAfter(IdleTimeout);
        try
        {
            using var response = await SendAsync(_endpoint, body, idle.Token, responseStarted, accounting).ConfigureAwait(false);
            // Once accepted, even a response with no visible text can contain usage, reasoning or a tool call.
            responseStarted?.Invoke();
            if (response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                using var json = await ReadJsonAsync(response.Content, idle.Token).ConfigureAwait(false);
                decoder.Read(json.RootElement, streaming: false);
            }
            else
            {
                await using var stream = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                var parser = SseParser.Create(new ResponseStream(stream));
                await foreach (var item in parser.EnumerateAsync(idle.Token).ConfigureAwait(false))
                {
                    idle.CancelAfter(IdleTimeout);
                    if (item.Data.AsSpan().Trim().SequenceEqual("[DONE]"))
                    {
                        decoder.EndOfStream();
                        break;
                    }
                    if (string.IsNullOrWhiteSpace(item.Data))
                        continue;
                    using var json = JsonDocument.Parse(item.Data);
                    decoder.Read(json.RootElement, streaming: true, item.EventType);
                    if (decoder.IsComplete)
                        break;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var reply = decoder.Finish(meter == null ? onUsage : null);
            if (capture != null)
                replay!.Remember(rows, tools, reply, capture, decoder.OutputOrder);
            completed = true;
            return reply;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The model stopped responding. Check the provider connection.");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The provider returned invalid JSON. Verify the protocol and endpoint.");
        }
        finally
        {
            meter?.Report(onUsage, failed: !completed);
        }
    }

    public Task<string> SummarizeAsync(string instruction, CancellationToken cancellationToken = default) =>
        ProviderSummary.SummarizeAsync(this, instruction, null, cancellationToken);

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        Uri url = _models;
        var models = new HashSet<string>(StringComparer.Ordinal);
        for (int page = 0; page < 20; page++)
        {
            using var response = await SendAsync(url, null, timeout.Token).ConfigureAwait(false);
            using var json = await ReadJsonAsync(response.Content, timeout.Token).ConfigureAwait(false);
            var root = json.RootElement;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("The endpoint did not return a model catalog.");
            int before = models.Count;
            foreach (var item in data.EnumerateArray())
                if (item.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } name)
                    models.Add(name);
            if (_options.Kind != ProviderKind.Anthropic || before == models.Count ||
                !root.TryGetProperty("has_more", out var more) || more.ValueKind != JsonValueKind.True ||
                !root.TryGetProperty("last_id", out var last) || last.GetString() is not { Length: > 0 } cursor)
                break;
            url = new UriBuilder(_models)
            {
                Query = (_models.Query.Length == 0 ? "" : _models.Query[1..] + "&") + "after_id=" + Uri.EscapeDataString(cursor)
            }.Uri;
        }
        return models.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private async Task<HttpResponseMessage> SendAsync(Uri url, Dictionary<string, object>? payload, CancellationToken cancellationToken,
        Action? responseStarted = null, ProviderUsage? accounting = null, DraftUsage? draft = null)
    {
        string? tier = payload == null ? null : _options.FastWindow?.Apply(_options.Kind, payload);
        byte[]? body = payload == null ? null : JsonSerializer.SerializeToUtf8Bytes(payload);
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
            if (body != null)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new("application/json");
                request.Headers.Accept.Add(new("text/event-stream"));
            }
            request.Headers.Accept.Add(new("application/json"));
            string? key = _options.ApiKey?.Trim();
            if (_options.Kind == ProviderKind.Anthropic)
            {
                request.Headers.Add("anthropic-version", "2023-06-01");
                if (tier == "fast") request.Headers.Add("anthropic-beta", "fast-mode-2026-02-01");
                if (!string.IsNullOrEmpty(key))
                    request.Headers.Add("x-api-key", key);
            }
            else if (!string.IsNullOrEmpty(key))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

            if (tier != null)
            {
                var window = _options.FastWindow!;
                cancellationToken.ThrowIfCancellationRequested();
                window.BeforeDispatch?.Invoke();
                // Serializing a large context or rechecking the route can cross the deadline.
                // Rebuild only in that case, before making the one physical request.
                if (tier != "normal" && !window.Active())
                {
                    payload!.Remove(tier == "fast" ? "speed" : "service_tier");
                    request.Headers.Remove("anthropic-beta");
                    request.Content!.Dispose();
                    request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload));
                    request.Content.Headers.ContentType = new("application/json");
                    tier = "normal";
                }
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (_options.BeforeRequestAsync is { } check)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await check(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            var pending = _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (draft != null)
            {
                // A reviewed draft owns the raw reply, including error counters.
                // It never enters compatibility fallback or retry handling.
                draft.Dispatched = true;
                return await pending.ConfigureAwait(false);
            }
            if (tier != null) accounting!.Dispatched(tier);
            var response = await pending.ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return response;
            var status = response.StatusCode;
            ProviderCooldown? cooldown = null;
            using (response)
            {
                if (status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                    cooldown = await ProviderCooldown.ReadAsync(response, cancellationToken, accounting).ConfigureAwait(false);
                else if (accounting != null)
                    await ProviderCooldown.ReadAsync(response, cancellationToken, accounting).ConfigureAwait(false);
                var media = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                // A gateway can report an error after accepting queued work. A positive flag
                // leaves the normal limits intact. A veto or conflicting flags also stop fallback.
                bool veto = response.Headers.NonValidated.TryGetValues("x-should-retry", out var flags) &&
                    (flags.Count != 1 || !flags.First().Trim().Equals("true", StringComparison.OrdinalIgnoreCase));
                if (veto || media is "text/event-stream" or "application/x-ndjson" or "application/json-seq" || cooldown?.ReplayBlocked == true)
                {
                    responseStarted?.Invoke();
                    throw StatusError(status, cooldown, review: true);
                }
                if (!AllowsRequestRetries) throw StatusError(status, cooldown);
                if (status is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity &&
                    payload?.ContainsKey("stream_options") == true &&
                    await RejectsStreamOptionsAsync(response.Content, cancellationToken).ConfigureAwait(false))
                {
                    _omitStreamOptions = true;
                    payload.Remove("stream_options");
                    body = JsonSerializer.SerializeToUtf8Bytes(payload);
                    continue;
                }
            }
            // Never replay a request once the provider has started a successful response.
            if (attempt == 0 && cooldown?.RetryDelay is { } delay)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                continue;
            }
            cancellationToken.ThrowIfCancellationRequested();
            throw StatusError(status, cooldown);
        }
    }

    private static async Task<bool> RejectsStreamOptionsAsync(HttpContent content, CancellationToken token)
    {
        // Strict Chat Completions implementations can reject the optional usage extension.
        // Match a specific rejection before making the one compatibility retry.
        try
        {
            await content.LoadIntoBufferAsync(32 * 1024, token).ConfigureAwait(false);
            string body = System.Text.Encoding.UTF8.GetString(await content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
            string[] markers = ["unknown", "unrecognized", "unexpected", "extra", "not supported", "unsupported"];
            return body.Contains("stream_options", StringComparison.OrdinalIgnoreCase) &&
                markers.Any(marker => body.Contains(marker, StringComparison.OrdinalIgnoreCase));
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    private static HttpRequestException StatusError(HttpStatusCode status, ProviderCooldown? cooldown, bool review = false)
    {
        // Provider bodies can echo request text or API keys. Only show known, safe diagnostics.
        string hint = status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Check the API key and model access.",
            HttpStatusCode.NotFound => "Check the base URL, protocol and model name.",
            HttpStatusCode.TooManyRequests => "Check the rate limit and available balance.",
            HttpStatusCode.RequestEntityTooLarge => "Compress the conversation or reduce the size of attachments.",
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => "Check the model, context length, tool and attachment support.",
            >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => "Enter the final endpoint URL. Redirects are disabled.",
            _ => "Check the provider status."
        };
        string advice = review ? " Automatic replay stopped. Check for queued work or completed actions before retrying." : "";
        return new($"Model provider returned HTTP {(int)status}. {hint}{cooldown?.Hint}{advice}", null, status);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await content.LoadIntoBufferAsync(16 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
        return JsonDocument.Parse(await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
    }

    // The .NET 11 SSE parser reads incrementally, but an unterminated event can fill its buffer.
    private sealed class ResponseStream(Stream source, int limit = 64 * 1024 * 1024) : Stream
    {
        private int _remaining = limit;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            _remaining -= read;
            if (_remaining < 0)
                throw new InvalidDataException("The provider exceeded the response size limit.");
            return read;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
