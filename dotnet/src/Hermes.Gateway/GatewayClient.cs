using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace Hermes.Gateway;

/// <summary>
/// A single profile's canonical Hermes gateway viewer. The owner retains all durable state and
/// execution. Reconnecting remounts live sessions and reconciles their event streams, but never
/// resubmits user input or starts a different backend in response to a remote connection failure.
/// </summary>
public sealed partial class GatewayClient : IAsyncDisposable
{
    readonly SemaphoreSlim _lifecycle = new(1, 1);
    readonly SemaphoreSlim _projection = new(1, 1);
    readonly ConcurrentDictionary<string, SessionState> _sessions = new();
    readonly ConcurrentDictionary<(string SessionId, string PromptId), GatewayPrompt> _prompts = new();
    readonly ConcurrentDictionary<string, PendingEdit> _edits = new();
    volatile GatewayConnection? _connection;
    Task? _events;
    IGatewayBootstrap? _local;
    Uri? _endpoint;
    bool _disposed;
    bool _picker;
    bool _clientIdentity;
    bool _sessionIdentity;
    bool _contextBudget;

    static readonly object Identity = new { name = "hermes-dotnet", kind = "desktop" };

    sealed class SessionState(GatewaySnapshot snapshot, bool summaryOnly, TranscriptWindow? history, GatewayRewindOwner owner,
        object connectionIdentity)
    {
        public readonly string Id = snapshot.Id;
        public readonly object ConnectionIdentity = connectionIdentity;
        public readonly GatewayRewindOwner Owner = owner;
        public object RewindMount = new();
        public object DiscardMount = new();
        public bool ChangingMount;
        public (long Revision, long Generation, string Epoch, long Sequence)? RewindBaseline;
        public readonly bool SummaryOnly = summaryOnly;
        public readonly TranscriptWindow? History = history;
        public readonly string Subscription = snapshot.SubscriptionId;
        public readonly string Epoch = snapshot.ReplayEpoch;
        public long Sequence = snapshot.LastSequence;
        public long Generation = snapshot.ExecutionGeneration;
        public long Revision = snapshot.Revision;
        public GatewayTodoState? TodoState = snapshot.TodoState;
        public readonly object SubagentMount = new();
        public readonly SemaphoreSlim SubagentAccess = new(1, 1);
        public long IncomingGeneration = snapshot.ExecutionGeneration;
        public string? CheckingSubagent;
        public readonly Queue<string> SideTasks = new();
        public readonly string? Workspace = snapshot.Cwd;
        public readonly string? Source = snapshot.Info.String("source");
        public object? BackgroundMount = snapshot.Info.Flag("archived") ? null : new();
        public long BackgroundSequence = snapshot.LastSequence;
        public readonly SemaphoreSlim ControlAccess = new(1, 1);
        public GatewayControlSnapshot? Control;
        public long ControlIncoming;
        public long ControlVersion;
        public WeakReference<GatewayControlResult>? GoalResume;
        public bool QueueHeld = snapshot.QueueHeld;
        public readonly GatewayQueueProjection Queue = new(snapshot);
        long _queueSequence = snapshot.LastSequence;

        public void QueueState(long sequence, bool held)
        {
            lock (this)
            {
                if (sequence <= _queueSequence) return;
                _queueSequence = sequence;
                QueueHeld = held;
            }
        }

        public void Advance(long? generation, long? revision)
        {
            lock (this)
            {
                if (generation > Generation)
                    Generation = generation.Value;
                if (revision > Revision)
                    Revision = revision.Value;
            }
        }
    }

    /// <summary>Raised on a worker thread. Post updates to the UI dispatcher without blocking the reader.</summary>
    public event Action<GatewayEvent>? Received;
    public event Action<Exception>? Disconnected;
    public bool IsConnected => _connection?.IsOpen == true;
    public string? ProfileId { get; private set; }
    public string? InstanceId { get; private set; }

    /// <summary>A stable scope for local UI data. Excludes tickets, bearer keys and owner process IDs.</summary>
    public string ConnectionScope
    {
        get
        {
            if (_endpoint == null || ProfileId == null) throw new InvalidOperationException("Connect to a gateway first.");
            // CLI discovery can allocate a new port each time the owner starts.
            string?[] identity = _local switch
            {
                LocalGateway cli => ["cli", cli.Executable, cli.Profile, ProfileId],
                SshGateway ssh => ["ssh", ssh.Target, ssh.Port, ssh.RemoteHermes, ssh.Profile, ProfileId],
                _ => ["websocket", _endpoint.GetLeftPart(UriPartial.Path), ProfileId]
            };
            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity)));
        }
    }

    GatewayConnection Connection => _connection is { IsOpen: true } connection ? connection :
        throw new IOException("Connect to a Hermes gateway before issuing a request.");

    SessionState Session(string sessionId) => _sessions.TryGetValue(sessionId, out var state)
        ? state : throw new InvalidOperationException("Create or resume this gateway session first.");

    public Task ConnectLocalAsync(string executable = "hermes", string? profile = null, bool start = true,
        CancellationToken cancellationToken = default) =>
        OpenAsync(new LocalGateway(executable, profile, start), null, false, cancellationToken);

    /// <summary>Attach with a one-use private grant over the Hermes WebSocket subprotocol.</summary>
    public Task ConnectAsync(Uri endpoint, string ticket, CancellationToken cancellationToken = default) =>
        OpenAsync(null, new GatewayDial(endpoint, ticket), false, cancellationToken);

    public Task ReconnectAsync(CancellationToken cancellationToken = default) =>
        OpenAsync(null, null, true, cancellationToken);

    /// <summary>Manual ticket connections need a new ticket for every upgrade.</summary>
    public Task ReconnectAsync(string ticket, CancellationToken cancellationToken = default) =>
        OpenAsync(null, new GatewayDial(_endpoint ?? throw new InvalidOperationException("No gateway has been connected."), ticket),
            true, cancellationToken);

    async Task OpenAsync(IGatewayBootstrap? local, GatewayDial? dial, bool reconnect, CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (reconnect)
            {
                if (ProfileId is null)
                    throw new InvalidOperationException("No previous connection to restore.");
                if (_local is null && dial is null)
                    throw new InvalidOperationException("Supply a fresh one-use remote gateway ticket.");
                if (_local is not null && dial is not null)
                    throw new InvalidOperationException("This connection obtains its own ticket.");
                local = _local;
            }
            else if (ProfileId is not null)
            {
                throw new InvalidOperationException("Reconnect this profile or use a new gateway client.");
            }

            await CloseAsync().ConfigureAwait(false);
            if (local is not null)
                dial = await local.AttachAsync(reconnect, cancellationToken).ConfigureAwait(false);
            ArgumentNullException.ThrowIfNull(dial);
            var connection = new GatewayConnection(local as SshGateway)
            {
                SessionChanging = frame =>
                {
                    ObserveRewindFence(frame);
                    ObserveDiscardFence(frame);
                    ObserveSideFence(frame);
                    ObserveQueueFence(frame);
                },
                SubagentChanging = ObserveSubagentFence,
                SideArriving = SideArriving,
                MountChanging = (owner, session) =>
                {
                    if (_sessions.TryGetValue(session, out var mounted) && mounted.ConnectionIdentity == owner.MountIdentity)
                        Volatile.Write(ref mounted.ChangingMount, true);
                    SuspendBackground(owner, session);
                },
                SideClosed = owner => RetireSideQuestions(connection: owner),
                ControlArriving = id =>
                {
                    if (_sessions.TryGetValue(id, out var state))
                        Interlocked.Increment(ref state.ControlIncoming);
                },
                HoldArriving = (id, epoch, sequence) =>
                {
                    if (_sessions.TryGetValue(id, out var state) && epoch == state.Epoch)
                        state.QueueState(sequence, true);
                }
            };
            try
            {
                await connection.ConnectAsync(dial.Endpoint, dial.Ticket, cancellationToken, dial.ProxyHeaders).ConfigureAwait(false);
                // Check identity before disclosing any old cursor, session ID or prompt to a new owner.
                var runtime = await connection.RequestAsync("runtime.describe", null, cancellationToken).ConfigureAwait(false);
                var profile = runtime.Require("profile_id");
                var instance = runtime.Require("instance_id");
                if (reconnect && (ProfileId != profile || InstanceId != instance))
                    InvalidateEdits();
                if ((dial.ProfileId != null && dial.ProfileId != profile) || (dial.InstanceId != null && dial.InstanceId != instance) ||
                    (reconnect && ProfileId != profile))
                    throw new InvalidDataException("Gateway profile or owner changed during attachment.");

                var features = runtime.Strings("capabilities");
                connection.TranscriptPaging = features.Contains("session-transcript-v1");
                connection.NativeSubagents = features.Contains("dotnet-session-subagents-v1");
                if (connection.NativeSubagents) connection.SubagentReads = 1;
                connection.NativeSideQuestions = features.Contains("dotnet-session-btw-v1");
                connection.NativeBackground = features.Contains("dotnet-session-background-v1");
                connection.NativeReview = connection.NativeBackground && features.Contains("dotnet-session-review-v1");
                if (connection.NativeBackground) connection.BackgroundTasks = 1;
                else if (features.Any(c => c.StartsWith("dotnet-session-", StringComparison.Ordinal)))
                    connection.BackgroundTasks = -1;
                connection.NativeQueue = features.Contains("dotnet-session-queue-v1");
                connection.NativeDiscard = features.Contains("dotnet-session-discard-v1");
                connection.LegacyDiscard = !features.Any(c => c.StartsWith("dotnet-session-", StringComparison.Ordinal));
                connection.NativeSelection = features.Contains("dotnet-session-selection-v1");
                if (connection.NativeSideQuestions) connection.SideQuestions = 1;
                _picker = features.Contains("session-list-picker-v1");
                _clientIdentity = features.Contains("client-identity-v1");
                _sessionIdentity = features.Contains("session-client-v1");
                _contextBudget = features.Contains("dotnet-session-context-budget-v1");
                await connection.RequestAsync("client.capabilities", new
                {
                    server_requests = true,
                    context_budget = _contextBudget ? true : (bool?)null,
                    client = _clientIdentity ? Identity : null
                }, cancellationToken).ConfigureAwait(false);
                _local = local;
                _endpoint = dial.Endpoint;
                ProfileId = profile;
                InstanceId = instance;
                _connection = connection;
                if (reconnect)
                    await RestoreAsync(connection, cancellationToken).ConfigureAwait(false);
                _events = Task.Run(() => ProcessEventsAsync(connection), CancellationToken.None);
            }
            catch
            {
                _connection = null;
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Invoke an additional method advertised by the connected gateway using its wire parameter names.</summary>
    public Task<JsonElement> RequestAsync(string method, object? parameters = null, CancellationToken cancellationToken = default) =>
        method == "prompt.resolve_unknown" ? throw new InvalidOperationException("Review the unknown admission first.") :
            Connection.RequestAsync(method, parameters, cancellationToken);

    async Task CloseAsync()
    {
        var connection = Interlocked.Exchange(ref _connection, null);
        if (connection is not null)
        {
            RetireSideQuestions(connection: connection);
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        if (_events is not null)
            await _events.ConfigureAwait(false);
        _events = null;
        _prompts.Clear();
        foreach (var state in _sessions.Values)
            lock (state)
            {
                state.Control = null;
                state.History?.Invalidate();
            }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            await CloseAsync().ConfigureAwait(false);
            InvalidateEdits();
            _local = null;
            _endpoint = null;
            _sessions.Clear();
        }
        finally
        {
            _lifecycle.Release();
        }
    }
}
