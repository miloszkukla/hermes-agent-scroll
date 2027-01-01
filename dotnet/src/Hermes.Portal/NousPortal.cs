using System.Net;
using System.Text.Json.Serialization;

namespace Hermes.Portal;

/// <summary>One in-memory Nous sign-in. Own one instance per profile and dispose it on profile changes.</summary>
public sealed partial class NousPortal : IDisposable
{
    public const string InferenceBaseUrl = "https://inference-api.nousresearch.com/v1";
    private const string PortalUrl = "https://portal.nousresearch.com";
    private const string Scope = "inference:invoke";
    private const string ClientId = "hermes-cli";
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(2);

    private readonly Lock _gate = new();
    private readonly HttpMessageInvoker _portal;
    private readonly HttpMessageHandler _inferenceTransport;
    private readonly TimeProvider _clock;
    private Session? _session;
    private bool _disposed;

    private sealed class Session
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly CancellationToken Lifetime;
        internal Grant? Current;
        internal TaskCompletionSource<Grant>? Rotation;

        internal Session() => Lifetime = Stop.Token;
    }

    private sealed class Grant(string access, DateTimeOffset expiresAt, string? refresh, DateTimeOffset? refreshExpiresAt)
    {
        internal readonly string Access = access;
        internal readonly DateTimeOffset ExpiresAt = expiresAt;
        internal readonly string? Refresh = refresh;
        internal readonly DateTimeOffset? RefreshExpiresAt = refreshExpiresAt;

        internal bool CanRefresh(DateTimeOffset now) => Refresh != null && (RefreshExpiresAt == null || RefreshExpiresAt > now);
        internal bool Fresh(DateTimeOffset now) => ExpiresAt - now > RefreshMargin;
    }

    public NousPortal() : this(Transport(), Transport()) { }

    internal NousPortal(HttpMessageHandler portalHandler, HttpMessageHandler inferenceHandler, TimeProvider? timeProvider = null)
    {
        _clock = timeProvider ?? TimeProvider.System;
        _portal = new HttpMessageInvoker(portalHandler);
        _inferenceTransport = inferenceHandler;
        InferenceClient = new HttpClient(new InferenceHandler(this, inferenceHandler))
        {
            BaseAddress = new Uri(InferenceBaseUrl + "/"),
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private static SocketsHttpHandler Transport() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(15)
    };

    /// <summary>Use with a Chat Completions provider and a null API key. The portal owns this client.</summary>
    [JsonIgnore]
    public HttpClient InferenceClient { get; }

    /// <summary>A caller-owned, one-shot chat client pinned to the current sign-in. Never resends a rejected request.</summary>
    public HttpClient CreateSideClient() => new(new InferenceHandler(this, _inferenceTransport, ActiveSession()))
    {
        BaseAddress = InferenceClient.BaseAddress,
        Timeout = Timeout.InfiniteTimeSpan
    };

    public static bool IsInferenceEndpoint(string? baseUrl) =>
        baseUrl == InferenceBaseUrl || baseUrl == InferenceBaseUrl + "/";

    public bool IsSignedIn
    {
        get
        {
            lock (_gate)
            {
                var now = _clock.GetUtcNow();
                return _session?.Current is { } grant && (grant.Fresh(now) || grant.CanRefresh(now));
            }
        }
    }

    public DateTimeOffset? ExpiresAt { get { lock (_gate) return _session?.Current?.ExpiresAt; } }

    /// <summary>Replace any previous login. Show the code before polling for approval.</summary>
    public async Task SignInAsync(Action<PortalVerification> showCode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(showCode);
        cancellationToken.ThrowIfCancellationRequested();
        Session? previous;
        Session session;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            previous = Detach();
            _session = session = new Session();
        }
        Cancel(previous);
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime, cancellationToken);
            var grant = await LoginAsync(showCode, linked.Token).ConfigureAwait(false);
            lock (_gate)
            {
                linked.Token.ThrowIfCancellationRequested();
                CheckCurrent(session);
                session.Current = grant;
            }
        }
        catch
        {
            Session? failed;
            lock (_gate) failed = _session == session ? Detach() : null;
            Cancel(failed);
            throw;
        }
    }

    /// <summary>Force a token rotation. Inference also refreshes automatically before expiration.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await ResolveAsync(ActiveSession(), true, null, cancellationToken).ConfigureAwait(false);
    }

    private Session ActiveSession()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _session?.Current == null ? throw PortalException.SignInRequired() : _session;
        }
    }

    private void CheckCurrent(Session session)
    {
        if (_session != session) throw new OperationCanceledException("The Nous sign-in was closed.");
    }

    private void Reject(Session session, Grant grant)
    {
        lock (_gate)
        {
            CheckCurrent(session);
            // A late 401 must never clear a newer grant or a rotation in progress.
            if (session.Current != grant || session.Rotation != null)
                throw new PortalException("stale_grant", "The model request used an older sign-in. Try again.", retryable: true);
            session.Current = null;
            throw PortalException.InvalidGrant();
        }
    }

    private async Task<Grant> ResolveAsync(Session session, bool force, Grant? challenged, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Grant current;
        TaskCompletionSource<Grant> rotation;
        bool start;
        lock (_gate)
        {
            CheckCurrent(session);
            current = session.Current ?? throw PortalException.SignInRequired();
            var now = _clock.GetUtcNow();
            start = session.Rotation == null;
            if (start)
            {
                // A concurrent request may already have redeemed the rejected token's grant.
                if ((!force || challenged != null && challenged != current) && current.Fresh(now))
                    return current;
                if (!current.CanRefresh(now))
                {
                    session.Current = null;
                    throw PortalException.SignInRequired();
                }
                session.Rotation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            rotation = session.Rotation!;
        }
        // A refresh token is single-use. One caller cancelling its wait must not discard
        // an in-flight rotation or cause a second caller to redeem the old token again.
        if (start) _ = RotateAsync(session, current, rotation);
        return await rotation.Task.WaitAsync(token).ConfigureAwait(false);
    }

    private async Task RotateAsync(Session session, Grant current, TaskCompletionSource<Grant> rotation)
    {
        try
        {
            var next = await RedeemAsync(current, session.Lifetime).ConfigureAwait(false);
            lock (_gate)
            {
                CheckCurrent(session);
                session.Current = next;
                session.Rotation = null;
                rotation.TrySetResult(next);
            }
        }
        catch (OperationCanceledException)
        {
            rotation.TrySetCanceled(session.Lifetime);
        }
        catch (Exception ex)
        {
            var error = ex as PortalException ?? PortalException.InvalidGrant();
            lock (_gate)
            {
                if (error.RequiresSignIn) session.Current = null;
                session.Rotation = null;
                rotation.TrySetException(error);
                _ = rotation.Task.Exception; // Every waiter may already have cancelled.
            }
        }
    }

    private Session? Detach()
    {
        var previous = _session;
        if (previous != null) previous.Current = null;
        _session = null;
        return previous;
    }

    private static void Cancel(Session? session)
    {
        if (session == null) return;
        session.Stop.Cancel();
        session.Stop.Dispose();
    }

    public void SignOut()
    {
        Session? previous;
        lock (_gate) previous = Detach();
        Cancel(previous);
    }

    public void Dispose()
    {
        Session? previous;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            previous = Detach();
        }
        Cancel(previous);
        InferenceClient.Dispose();
        _portal.Dispose();
    }
}
