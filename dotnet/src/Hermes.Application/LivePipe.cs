using System.Buffers.Text;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Application;

internal sealed record LivePipeFrame(long Revision, long BaseSequence, string Text)
{
    public override string ToString() => $"Live preview {Revision} at row {BaseSequence}";
}

/// <summary>One ephemeral local viewer. The owner never awaits a viewer, a database read or a pipe write in Publish.</summary>
internal sealed partial class LivePipe : IDisposable
{
    internal const string InvitationPrefix = "hermes-live:";
    internal const int InvitationLength = 55;
    internal const int MaxTextBytes = 64 * 1024;
    private const PipeOptions Options = PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly LivePipeFrame Empty = new(0, 0, "");
    private static readonly LivePipeFrame End = new(-1, 0, "");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private LivePipeFrame _latest = Empty;
    private volatile bool _connected;
    private volatile bool _closed;

    internal string Invitation { get; }
    internal DateTimeOffset ExpiresAt { get; }
    internal bool Connected => _connected && !_closed;
    internal bool Closed => _closed;
    internal Task Completion { get; }

    internal static bool ValidInvitation(string? invitation)
    {
        if (invitation?.Length != InvitationLength || !invitation.StartsWith(InvitationPrefix, StringComparison.Ordinal))
            return false;
        // Reject noncanonical encodings, including an alternate spelling of the final character.
        var body = invitation.AsSpan(InvitationPrefix.Length);
        return body.IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_") < 0 &&
            "AEIMQUYcgkosw048".Contains(body[^1]);
    }

    private static IOException Unavailable() => new("Live viewing is unavailable. Check the invitation and selected private chat." +
        (OperatingSystem.IsWindows() ? "" : " Both clients need the same short temporary directory."));

    internal static LivePipe Create(Profile profile, SessionStore store, string sessionId, TimeSpan? wait = null)
    {
        try
        {
            var expiry = wait ?? TimeSpan.FromMinutes(2);
            if (expiry <= TimeSpan.Zero || expiry > TimeSpan.FromMinutes(2)) throw Unavailable();
            return new(new Scope(profile, store, sessionId), expiry);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { throw Unavailable(); }
    }

    private LivePipe(Scope scope, TimeSpan wait)
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var server = new NamedPipeServerStream(scope.Name(key), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            Options | PipeOptions.FirstPipeInstance, 4096, 4096);
        Invitation = InvitationPrefix + Base64Url.EncodeToString(key);
        ExpiresAt = DateTimeOffset.UtcNow + wait;
        _stop.CancelAfter(wait);
        Completion = Task.Run(() => ServeAsync(server, scope, key));
    }

    internal void Publish(long baseSequence, string visibleText)
    {
        if (_closed || baseSequence < 0 || visibleText == null) return;
        // Keep only the latest replacement. Byte and scalar validation happen on the pipe task.
        if (baseSequence == 0 || visibleText.Length > MaxTextBytes) visibleText = "";
        lock (_gate)
        {
            if (_closed || _latest.BaseSequence > baseSequence && baseSequence != 0) return;
            _latest = new(_latest.Revision + 1, baseSequence, visibleText);
        }
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        try { _ = _stop.CancelAsync(); }
        catch (ObjectDisposedException) { }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, Scope scope, byte[] key)
    {
        var token = _stop.Token;
        try
        {
            await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
            using var wire = await Wire.OpenAsync(pipe, scope, key, owner: true, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            _stop.CancelAfter(Lifetime);
            _connected = true;
            await wire.WriteAsync(Empty, token).ConfigureAwait(false);
            // After authentication a viewer can only read. Any byte or disconnect retires the invitation.
            var input = pipe.ReadAsync(new byte[1], token).AsTask();
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(125));
            long revision = 0;
            int quiet = 0;
            try
            {
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    if (input.IsCompleted) return;
                    LivePipeFrame frame;
                    lock (_gate) frame = _latest;
                    if (frame.Revision == revision && ++quiet < 16) continue;
                    quiet = 0;
                    long tail = scope.Check();
                    token.ThrowIfCancellationRequested();
                    if (frame.Revision == revision) frame = Empty; // authenticated heartbeat
                    else
                    {
                        revision = frame.Revision;
                        if (frame.BaseSequence != tail || !SafeText(frame.Text)) frame = new(revision, tail, "");
                    }
                    await wire.WriteAsync(frame, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await wire.WriteAsync(End, finish.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* Viewing cannot cancel a provider turn. */ }
        finally
        {
            _closed = true;
            lock (_gate) _latest = Empty;
            CryptographicOperations.ZeroMemory(key);
            pipe.Dispose();
            _stop.Dispose();
        }
    }

    internal static async Task ObserveAsync(Profile profile, SessionStore store, string sessionId,
        string invitation, Action<LivePipeFrame> receive, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!ValidInvitation(invitation)) throw Unavailable();
        byte[] key = Base64Url.DecodeFromChars(invitation.AsSpan(InvitationPrefix.Length));
        try
        {
            var scope = new Scope(profile, store, sessionId);
            using var pipe = new NamedPipeClientStream(".", scope.Name(key), PipeDirection.InOut, Options,
                TokenImpersonationLevel.Identification);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(Timeout);
            await pipe.ConnectAsync(limit.Token).ConfigureAwait(false);
            using var wire = await Wire.OpenAsync(pipe, scope, key, owner: false, limit.Token).ConfigureAwait(false);
            limit.CancelAfter(Lifetime + Timeout);
            long revision = -1;
            while (true)
            {
                var frame = await wire.ReadAsync(limit.Token).ConfigureAwait(false);
                long tail = scope.Check();
                limit.Token.ThrowIfCancellationRequested();
                if (revision == -1 && frame != Empty) throw Unavailable();
                if (frame == End) return;
                if (frame == Empty && revision >= 0) continue;
                if (frame.Revision <= revision || frame.BaseSequence < 0 || frame.BaseSequence > tail ||
                    frame.BaseSequence == 0 && frame.Text.Length != 0 || !SafeText(frame.Text)) throw Unavailable();
                revision = frame.Revision;
                receive(frame.BaseSequence == tail || frame == Empty ? frame : new(revision, tail, ""));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            token.ThrowIfCancellationRequested();
            throw Unavailable();
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static bool SafeText(string text) => Utf8.GetByteCount(text) <= MaxTextBytes &&
        !text.Contains(InvitationPrefix, StringComparison.OrdinalIgnoreCase) &&
        !text.Any(c => FileAccessPolicy.UnsafeControl(c) && c is not ('\r' or '\n' or '\t'));
}
