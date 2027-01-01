using System.Text.Json;
using System.Threading.Channels;

namespace Hermes.Codex;

// The process owner owns both pipes. A wire is single-use, even on a failed handshake.
internal sealed partial class CodexWire : ICodexWire, IAsyncDisposable
{
    private const int FrameLimit = 2 * 1024 * 1024;
    private const int NoticeLimit = 8 * 1024 * 1024;
    private readonly Stream _output;
    private readonly Stream _input;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<long, Pending> _pending = [];
    private readonly Channel<(CodexNotice Notice, int Size)> _notices =
        Channel.CreateBounded<(CodexNotice, int)>(1024);
    private int _queuedBytes;
    private long _nextId;
    private bool _refusing;
    private bool _closed;
    private bool _abandoned;

    private sealed class Pending
    {
        internal readonly TaskCompletionSource<JsonElement> Reply =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Sent;
    }

    private CodexWire(Stream output, Stream input)
    {
        _output = output;
        _input = input;
    }

    internal Task Completion => _completion.Task;

    internal static async Task<CodexWire> ConnectAsync(Stream output, Stream input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var wire = new CodexWire(output, input);
        try
        {
            var result = await wire.RequestAsync("initialize", new
            {
                clientInfo = new { name = "hermes_native", title = "Hermes", version = "1.0.0" },
                capabilities = new { experimentalApi = true, explicitGatewayOauth = true }
            }, token).ConfigureAwait(false);
            if (result.GetProperty("codexHome").GetString() != "/data" ||
                result.GetProperty("platformFamily").GetString() != "unix" ||
                result.GetProperty("platformOs").GetString() != "linux" ||
                string.IsNullOrWhiteSpace(result.GetProperty("userAgent").GetString()))
                throw Failure();
            await wire.SendAsync(Frame(new { method = "initialized" }), null, token).ConfigureAwait(false);
            wire.Check();
            return wire;
        }
        catch
        {
            wire.Close();
            token.ThrowIfCancellationRequested();
            throw Failure();
        }
    }

    public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
    {
        if (method is not ("account/read" or "account/login/start" or "account/login/cancel" or
            "account/logout" or "thread/start" or "turn/start" or "turn/interrupt"))
            throw Failure();
        return RequestAsync(method, parameters, token);
    }

    private async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long id;
        var pending = new Pending();
        lock (_gate)
        {
            CheckLocked();
            if (_pending.Count >= 2 || (_abandoned && method is not ("turn/interrupt" or "account/login/cancel")))
                throw Failure();
            id = checked(++_nextId);
            _pending.Add(id, pending);
        }
        try
        {
            var bytes = RequestFrame(id, method, parameters);
            await SendAsync(bytes, pending, token).ConfigureAwait(false);
            if (id == 1) _ = Task.Run(PumpAsync);
            var result = await pending.Reply.Task.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Check();
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Do not mistake a late reply for the interrupt's reply. Its slot remains bounded
            // and is retired only by the exact matching response or wire disposal.
            lock (_gate)
            {
                if (pending.Sent) _abandoned = true;
                else _pending.Remove(id);
            }
            throw new OperationCanceledException(token);
        }
        catch
        {
            Close();
            throw Failure();
        }
    }

    public bool TryRead(out CodexNotice? notice)
    {
        lock (_gate)
        {
            CheckLocked();
            if (_notices.Reader.TryRead(out var entry))
            {
                _queuedBytes -= entry.Size;
                notice = entry.Notice;
                return true;
            }
            notice = null;
            return false;
        }
    }

    public async Task<CodexNotice> ReadAsync(CancellationToken token)
    {
        while (await _notices.Reader.WaitToReadAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (TryRead(out var notice)) return notice!;
        }
        throw Failure();
    }

    private async Task SendAsync(byte[] frame, Pending? pending, CancellationToken token, bool denial = false)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        var stop = linked.Token;
        linked.CancelAfter(TimeSpan.FromSeconds(denial ? 2 : 10));
        await _writer.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            // Even an implementation that blocks before returning a ValueTask must not pin
            // the owner's cancellation or disposal path. A partial write retires this wire.
            var write = Task.Run(async () =>
            {
                try
                {
                    lock (_gate)
                    {
                        if (_closed || stop.IsCancellationRequested) throw Failure();
                        // A queued client call must yield the writer to the refusal. It remains
                        // unsent and waits for Close to fail it after the refusal has flushed.
                        if (_refusing && !denial) return;
                        if (pending != null) pending.Sent = true;
                    }
                    await _input.WriteAsync(frame, stop).ConfigureAwait(false);
                    await _input.FlushAsync(stop).ConfigureAwait(false);
                }
                catch { throw Failure(); }
            });
            await write.WaitAsync(stop).ConfigureAwait(false);
        }
        catch
        {
            Close();
            token.ThrowIfCancellationRequested();
            throw Failure();
        }
        finally { _writer.Release(); }
    }

    private static InvalidOperationException Failure() =>
        new("The private Codex connection closed or returned unsupported data.");

    private void Check()
    {
        lock (_gate) CheckLocked();
    }

    private void CheckLocked()
    {
        if (_closed || _refusing) throw Failure();
    }

    private void Close()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _notices.Writer.TryComplete();
            while (_notices.Reader.TryRead(out _)) { }
            foreach (var request in _pending.Values) request.Reply.TrySetResult(default);
            _pending.Clear();
            _completion.TrySetResult();
        }
        _ = _stop.CancelAsync();
    }

    public ValueTask DisposeAsync()
    {
        Close();
        return ValueTask.CompletedTask;
    }
}
