using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Hermes.Mcp;

public sealed partial class McpSession
{
    // One connection, one initialized notice and the requested list pages. Guard
    // both process creation and actual SDK sends, including the HTTP handshake.
    private sealed class ProbeTransport(IClientTransport source, Action current, CancellationTokenSource lifetime)
        : IClientTransport, IAsyncDisposable
    {
        private ProbeLink? _link;
        private int _opened, _disposed;
        public string Name => source.Name;
        internal bool Rejected => _link?.Rejected == true;

        public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _opened, 1) != 0) throw new InvalidDataException();
            current();
            lifetime.Token.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            var connected = await source.ConnectAsync(cancellationToken).ConfigureAwait(false);
            return _link = new ProbeLink(connected, current, lifetime);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                if (_link != null)
                    await _link.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            finally
            {
                if (source is IAsyncDisposable factory)
                    await factory.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }
    }

    private sealed class ProbeLink(ITransport inner, Action current, CancellationTokenSource lifetime)
        : ChannelReader<JsonRpcMessage>, ITransport
    {
        private readonly object _gate = new();
        private RequestId? _pending;
        private Task? _closing;
        private bool _initialized, _ready;
        private int _pages, _entries, _messages, _nodes;
        private int _remaining = 4 * 1024 * 1024;
        internal volatile bool Rejected;

        public string? SessionId => inner.SessionId;
        public ChannelReader<JsonRpcMessage> MessageReader => this;
        public override Task Completion => inner.MessageReader.Completion;

        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (Rejected || _closing != null || _pending.HasValue) throw new InvalidDataException();
                switch (message)
                {
                    case JsonRpcRequest { Method: "initialize" } init when !_initialized:
                        _pending = init.Id;
                        _initialized = true;
                        break;
                    case JsonRpcNotification { Method: "notifications/initialized" } when _initialized && !_ready:
                        _ready = true;
                        break;
                    case JsonRpcRequest { Method: "tools/list" } list when _ready && ++_pages <= 16:
                        _pending = list.Id;
                        break;
                    default:
                        throw new InvalidDataException();
                }
            }
            current();
            lifetime.Token.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            return inner.SendMessageAsync(message, cancellationToken);
        }

        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) =>
            inner.MessageReader.WaitToReadAsync(cancellationToken);

        public override bool TryRead([MaybeNullWhen(false)] out JsonRpcMessage item)
        {
            if (!inner.MessageReader.TryRead(out item)) return false;
            try
            {
                lock (_gate)
                {
                    if (Rejected || ++_messages > 128) throw new InvalidDataException();
                    switch (item)
                    {
                        case JsonRpcNotification notice when notice.Method is { Length: > 0 and <= 256 } &&
                            notice.Method != "notifications/tools/list_changed":
                            Measure(notice.Params);
                            break;
                        case JsonRpcResponse reply when _pending is { } id && reply.Id.Equals(id) &&
                            reply.Result is JsonObject result:
                            Measure(result);
                            if (_ready && (result["tools"] is not JsonArray tools || (_entries += tools.Count) > 1536))
                                throw new InvalidDataException();
                            _pending = null;
                            break;
                        default:
                            // No requests from the server, changed lists, unexpected responses or errors.
                            throw new InvalidDataException();
                    }
                }
                return true;
            }
            catch (Exception)
            {
                Rejected = true;
                _ = lifetime.CancelAsync();
                throw new InvalidDataException("MCP inspection could not accept this response.");
            }
        }

        // Bound the entire SDK projection before the typed tool list is materialized,
        // including hidden, filtered, unknown and notification fields.
        private void Measure(JsonNode? node, int depth = 0)
        {
            if (depth > 32 || ++_nodes > 65_536) throw new InvalidDataException();
            Spend(2);
            switch (node)
            {
                case JsonObject obj:
                    foreach (var (key, value) in obj)
                    {
                        Spend(Encoding.UTF8.GetByteCount(key) + 3);
                        Measure(value, depth + 1);
                    }
                    break;
                case JsonArray array:
                    foreach (var value in array) Measure(value, depth + 1);
                    break;
                case JsonValue item when item.TryGetValue<JsonElement>(out var scalar):
                    Spend(JsonMarshal.GetRawUtf8Value(scalar).Length);
                    break;
                case null:
                    Spend(4);
                    break;
                default:
                    throw new InvalidDataException();
            }
        }

        private void Spend(int bytes)
        {
            if (bytes < 0 || bytes > _remaining) throw new InvalidDataException();
            _remaining -= bytes;
        }

        public ValueTask DisposeAsync()
        {
            lock (_gate) return new ValueTask(_closing ??= inner.DisposeAsync().AsTask());
        }
    }
}
