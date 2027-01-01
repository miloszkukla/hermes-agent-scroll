using System.Net;
using System.Net.Sockets;
using Hermes.Core;

namespace Hermes.Runtime;

/// <summary>
/// A single turn's ordered provider chain. Successful transitions persist across the remaining tool rounds.
/// The host supplies complete, independently authenticated options and approves each new destination.
/// </summary>
public sealed class FallbackChatProvider : IChatProvider
{
    public const int MaximumFallbacks = 3;

    private readonly string _primaryModel;
    private readonly ProviderOptions[] _fallbacks;
    private readonly Func<ProviderOptions, IChatProvider> _createProvider;
    private readonly Func<int, CancellationToken, Task<bool>> _confirmSwitch;
    private IChatProvider _active;
    private int _index;
    private int _inFlight;

    /// <summary>Zero for the primary, then one through three in order of approval.</summary>
    public int ActiveIndex => Volatile.Read(ref _index);
    public string ActiveModel
    {
        get
        {
            int index = ActiveIndex;
            return index == 0 ? _primaryModel : _fallbacks[index - 1].Model;
        }
    }

    /// <param name="primary">The already configured primary provider.</param>
    /// <param name="primaryModel">Model for primary usage accounting.</param>
    /// <param name="fallbacks">Complete settings for each independent fallback destination.</param>
    /// <param name="createProvider">Called with exactly the approved settings, without inheriting primary credentials.</param>
    /// <param name="confirmSwitch">Approves the zero-based index in the fallback list before provider creation.</param>
    public FallbackChatProvider(IChatProvider primary, string primaryModel, IReadOnlyList<ProviderOptions> fallbacks,
        Func<ProviderOptions, IChatProvider> createProvider, Func<int, CancellationToken, Task<bool>> confirmSwitch)
    {
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentException.ThrowIfNullOrWhiteSpace(primaryModel);
        ArgumentNullException.ThrowIfNull(fallbacks);
        ArgumentNullException.ThrowIfNull(createProvider);
        ArgumentNullException.ThrowIfNull(confirmSwitch);
        _fallbacks = fallbacks.Take(MaximumFallbacks + 1).ToArray();
        if (_fallbacks.Length > MaximumFallbacks || _fallbacks.Any(option => string.IsNullOrWhiteSpace(option?.Model)))
            throw new ArgumentException("Configure up to three named fallback models.", nameof(fallbacks));
        _active = primary;
        _primaryModel = primaryModel;
        _createProvider = createProvider;
        _confirmSwitch = confirmSwitch;
    }

    private static bool Eligible(HttpRequestException error) => error.StatusCode switch
    {
        HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or
            HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout => true,
        null => error.HttpRequestError == HttpRequestError.NameResolutionError ||
            error.HttpRequestError == HttpRequestError.ConnectionError &&
            error.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused },
        _ => false
    };

    public Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition> tools,
        Action<string> onText, Action<TokenUsage>? onUsage = null, CancellationToken cancellationToken = default) =>
        CompleteWithReplayAsync(messages, tools, onText, onUsage, cancellationToken, null);

    internal async Task<ChatMessage> CompleteWithReplayAsync(IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools, Action<string> onText, Action<TokenUsage>? onUsage,
        CancellationToken cancellationToken, ToolReplay? replay)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _inFlight, 1) != 0)
            throw new InvalidOperationException("This turn already has a model request in progress.");
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Keep typed reasoning local even if a custom fallback reads the message objects directly.
                var input = _index > 0 && messages.Any(row => row.Reasoning != null)
                    ? messages.Select(row => row with { Reasoning = null }).ToArray() : messages;
                var attempt = new Attempt(onText, onUsage);
                try
                {
                    var reply = _active is HttpChatProvider http
                        ? await http.CompleteObservedAsync(input, tools, attempt.Text, attempt.Usage,
                            cancellationToken, attempt.Accepted, replay).ConfigureAwait(false)
                        : await _active.CompleteAsync(input, tools, attempt.Text, attempt.Usage,
                            cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    return reply;
                }
                catch (HttpRequestException error)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!attempt.Close() || _index == _fallbacks.Length || !Eligible(error) ||
                        _active is HttpChatProvider { AllowsRequestRetries: false })
                        throw;
                }
                finally
                {
                    attempt.Close();
                }

                // Approval and creation failures must never be treated as failures from the model endpoint.
                cancellationToken.ThrowIfCancellationRequested();
                bool approved = await _confirmSwitch(_index, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!approved)
                    throw new InvalidOperationException("Fallback declined. The request was not sent to the proposed provider.");
                var next = _createProvider(_fallbacks[_index]);
                cancellationToken.ThrowIfCancellationRequested();
                _active = next ?? throw new InvalidOperationException("The selected fallback provider is unavailable.");
                replay?.Clear();
                Volatile.Write(ref _index, _index + 1);
            }
        }
        finally
        {
            Volatile.Write(ref _inFlight, 0);
        }
    }

    private sealed class Attempt(Action<string> onText, Action<TokenUsage>? onUsage)
    {
        // An accepted HTTP response, text or usage irrevocably closes this attempt's replay window.
        // Closing atomically also suppresses late callbacks from a failed provider.
        private const int Started = 1, Closed = 2;
        private int _state;
        private bool Start() => Interlocked.CompareExchange(ref _state, Started, 0) != Closed;
        public void Accepted() => Start();
        public bool Close() => Interlocked.Exchange(ref _state, Closed) == 0;
        public void Text(string text) { if (Start()) onText(text); }
        public void Usage(TokenUsage usage) { if (Start()) onUsage?.Invoke(usage); }
    }
}
