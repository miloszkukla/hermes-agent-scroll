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

    sealed class SessionState(GatewaySnapshot snapshot)
    {
        public readonly string Id = snapshot.Id;
        public readonly string Subscription = snapshot.SubscriptionId;
        public readonly string Epoch = snapshot.ReplayEpoch;
        public long Sequence = snapshot.LastSequence;
        public long Generation = snapshot.ExecutionGeneration;
        public long Revision = snapshot.Revision;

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
            var connection = new GatewayConnection(local as SshGateway);
            try
            {
                await connection.ConnectAsync(dial.Endpoint, dial.Ticket, cancellationToken, dial.ProxyHeaders).ConfigureAwait(false);
                // Check identity before disclosing any old cursor, session ID or prompt to a new owner.
                var runtime = await connection.RequestAsync("runtime.describe", null, cancellationToken).ConfigureAwait(false);
                var profile = runtime.Require("profile_id");
                var instance = runtime.Require("instance_id");
                if ((dial.ProfileId != null && dial.ProfileId != profile) || (dial.InstanceId != null && dial.InstanceId != instance) ||
                    (reconnect && ProfileId != profile))
                    throw new InvalidDataException("Gateway profile or owner changed during attachment.");

                var features = runtime.Strings("capabilities");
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
        Connection.RequestAsync(method, parameters, cancellationToken);

    async Task CloseAsync()
    {
        var connection = Interlocked.Exchange(ref _connection, null);
        if (connection is not null)
            await connection.DisposeAsync().ConfigureAwait(false);
        if (_events is not null)
            await _events.ConfigureAwait(false);
        _events = null;
        _prompts.Clear();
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
            _local = null;
            _endpoint = null;
            _sessions.Clear();
            _edits.Clear();
        }
        finally
        {
            _lifecycle.Release();
        }
    }
}
