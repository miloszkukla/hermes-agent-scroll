using System.Text;
using System.Text.Json;
using Hermes.Application;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.SessionServer;

/// <summary>
/// A single owner for this API profile. Serialize state transitions at the registry, never
/// provider work or socket sends. Viewers can leave, join or reconnect during a live turn.
/// </summary>
internal sealed partial class SessionAuthority : IAsyncDisposable
{
    readonly AgentHost _host;
    readonly ApiSessionRegistry _registry;
    readonly string? _workspace;
    readonly GroupAuthority? _groups;
    readonly HashSet<Viewer> _groupViewers = [];
    readonly Dictionary<string, LiveSession> _sessions = [];
    readonly CancellationTokenSource _stopping;
    readonly HashSet<Task> _workers = [];
    int _disposed;
    internal string InstanceId { get; } = Wire.Id();
    string ProfileId => _registry.ProfileId;
    long Epoch => _registry.Epoch;

    enum QueueHold { None, Temporary, Stored, Recovered }

    sealed class LiveSession(string id, long generation)
    {
        internal readonly string Id = id;
        internal readonly string ReplayEpoch = Wire.Id();
        internal readonly Dictionary<Viewer, string> Subscriptions = [];
        internal readonly Queue<(JsonElement Event, int Size)> History = [];
        internal readonly List<Turn> Pending = [];
        internal long Generation = generation;
        internal long Sequence;
        internal int HistorySize;
        internal QueueHold Hold;
        internal bool Held => Hold != QueueHold.None;
        internal Turn? Current;
        internal Prompt? Question;
        internal string? Answered;
    }

    sealed class Turn(Receipt receipt, string text, ChatAttachment[] images, int encodedTextBytes, int inputSize)
    {
        internal Receipt Receipt = receipt;
        internal readonly string Text = text;
        internal readonly ChatAttachment[] Images = images;
        internal readonly int EncodedTextBytes = encodedTextBytes;
        internal readonly int InputSize = inputSize;
        internal readonly StringBuilder Partial = new();
        internal readonly List<Correction> Corrections = [];
        internal TurnSteering? Steering;
        internal ChatMessage? StoredResponse;
        internal int DirectSize;
        internal CancellationTokenSource? Cancel;
        internal DateTimeOffset Started;
        internal int Segment;
    }

    sealed record Correction(string Submission, Task<ChatMessage?> Committed, Turn? Source)
    {
        internal bool Answered;
        internal ChatMessage? Row => Committed.IsCompletedSuccessfully ? Committed.Result : null;
    }

    sealed record Prompt(string Id, string Kind, object Payload, TaskCompletionSource<string> Answer);

    internal SessionAuthority(AgentHost host, ApiSessionRegistry registry, string? approvedWorkspace,
        IReadOnlyList<string>? groupProfiles, CancellationToken stopping)
    {
        if (registry.Host != host) throw new ArgumentException("Use the session registry belonging to this agent host.");
        _host = host;
        _registry = registry;
        var profiles = groupProfiles?.ToArray();
        if (profiles != null && (profiles.Length is < 2 or > 6 ||
            profiles.Distinct(StringComparer.OrdinalIgnoreCase).Count() != profiles.Length ||
            profiles.Except(host.Profile.Names(), StringComparer.Ordinal).Any()))
            throw new ArgumentException("Select two to six distinct existing local group profiles.", nameof(groupProfiles));
        if (approvedWorkspace != null)
        {
            _workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(approvedWorkspace));
            if (!Directory.Exists(_workspace) || new DirectoryInfo(_workspace).LinkTarget != null)
                throw new ArgumentException("Choose an existing workspace directory without a symbolic link.");
        }
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        try
        {
            if (profiles != null)
                _groups = new GroupAuthority(host, registry, profiles, GroupChanged, _stopping.Token);
        }
        catch
        {
            _stopping.Dispose();
            throw;
        }
        registry.Changed += ExternalChange;
    }

    internal object Ready => new
    {
        jsonrpc = "2.0", method = "event",
        @params = new
        {
            type = "gateway.ready",
            payload = new
            {
                skin = new { }, change_events = _groups != null, replay_epoch = InstanceId, session_authority = true,
                reply_surface = true, replay_paging = true
            }
        }
    };

    void CheckProfile(JsonElement p)
    {
        if (_stopping.IsCancellationRequested) throw new RpcFault("stopping");
        if (p.Text("profile") is { } profile && profile != _host.Profile.Name && profile != ProfileId)
            throw new RpcFault("profile_mismatch");
    }

    internal object Dispatch(Viewer viewer, string method, JsonElement p)
    {
        lock (_registry.Gate)
        {
            CheckProfile(p);
            if (method == "client.capabilities")
            {
                viewer.ContextBudget = p.Flag("context_budget", false);
                return new { server_requests = Array.Empty<string>() };
            }
            if (method == "groups.capabilities") return GroupAuthority.Capabilities(_groups, ProfileId);
            if (method.StartsWith("groups.", StringComparison.Ordinal))
                return _groups?.Dispatch(method, p) ?? throw new RpcFault("groups_disabled");
            return method switch
            {
                "ping" => new { pong = true },
                "gateway.capabilities" => new { per_session_exclusive_submit = true },
                "runtime.describe" => new
                {
                    instance_id = InstanceId, profile_id = ProfileId, authority_epoch = Epoch,
                    capabilities = new[] { "session-list-picker-v1", "dotnet-session-context-budget-v1" },
                    session_create = new
                    {
                        sources = new[] { "gui", "cli", "tui", "oneshot" },
                        parameters = new[] { "request_id", "source", "cwd", "title", "model" }
                    }
                },
                "session.create" => Create(viewer, p),
                "session.list" => List(p),
                "session.resume" => Mount(viewer, Find(p.Require("session_id")), p.Flag("omit_messages", false)),
                "session.detach" => Detach(viewer, p),
                "session.info" => Info(Find(p.Require("session_id"))),
                "session.events.since" => Replay(p),
                "session.mutate" => Mutate(viewer, p),
                "session.transcript" => Transcript(p),
                "session.interrupt" => Interrupt(viewer, p),
                "session.steer" => Steer(viewer, p),
                "prompt.submit" => Submit(viewer, p),
                "prompt.receipt" => CheckReceipt(p),
                "prompt.cancel" => Cancel(viewer, p),
                "prompt.replace_queued" => Submit(viewer, p, replacing: true),
                "prompt.steer_queued" => SteerQueued(viewer, p),
                "prompt.send_queued_next" => SendNext(viewer, p),
                "prompt.resume_queue" => ResumeQueue(viewer, p),
                "approval.respond" or "clarify.respond" => Respond(viewer, method, p),
                "slash.exec" => Slash(viewer, p),
                _ => throw new RpcFault("unknown_method", -32601)
            };
        }
    }

    bool Allowed(SessionInfo session) => string.Equals(session.Workspace, _workspace,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    SessionInfo Find(string id) =>
        _registry.Get(id) is { } chat && Allowed(chat) ? chat : throw new RpcFault("not_found", -32004);

    bool Running(string id) =>
        (_sessions.TryGetValue(id, out var state) && state.Current != null) || _registry.HttpActive(id);

    LiveSession Mounted(Viewer viewer, string id)
    {
        Find(id);
        if (!_sessions.TryGetValue(id, out var state) || !state.Subscriptions.ContainsKey(viewer))
            throw new RpcFault("not_attached");
        return state;
    }

    internal void RequireMounted(Viewer viewer, string id)
    {
        lock (_registry.Gate) Mounted(viewer, id);
    }

    LiveSession GetOrCreate(string id)
    {
        if (_sessions.TryGetValue(id, out var state)) return state;
        if (_sessions.Count >= 64)
        {
            var idle = _sessions.Values.FirstOrDefault(x => x.Subscriptions.Count == 0 && x.Current == null &&
                (x.Pending.Count == 0 || x.Hold is QueueHold.Stored or QueueHold.Recovered));
            if (idle != null) _sessions.Remove(idle.Id);
            else if (_sessions.Count >= 256) throw new RpcFault("too_many_sessions");
        }
        state = new LiveSession(id, _registry.State(id).Generation);
        foreach (var (admission, input, size) in _registry.RestoreHeld(id).ToArray())
        {
            var textBytes = JsonSerializer.SerializeToUtf8Bytes(input.Text).Length;
            state.Pending.Add(new Turn(Lookup(id, admission), input.Text, input.Images, textBytes, size));
        }
        if (state.Pending.Count != 0) state.Hold = QueueHold.Recovered;
        return _sessions[id] = state;
    }

    internal void Register(Viewer viewer)
    {
        lock (_registry.Gate)
            if (_groups != null) _groupViewers.Add(viewer);
    }

    void GroupChanged(string roomId)
    {
        var frame = JsonSerializer.SerializeToUtf8Bytes(new
        {
            jsonrpc = "2.0", method = "event",
            @params = new { type = "groups.changed", payload = new { room_ids = new[] { roomId }, broadcast_id = Wire.Id() } }
        });
        foreach (var viewer in _groupViewers) viewer.Enqueue(frame);
    }

    internal void Detach(Viewer viewer)
    {
        lock (_registry.Gate)
        {
            _groupViewers.Remove(viewer);
            foreach (var state in _sessions.Values) state.Subscriptions.Remove(viewer);
        }
    }

    object Detach(Viewer viewer, JsonElement p)
    {
        var id = p.Require("session_id");
        var subscription = p.Require("subscription_id");
        var detached = _sessions.TryGetValue(id, out var state) &&
            state.Subscriptions.GetValueOrDefault(viewer) == subscription && state.Subscriptions.Remove(viewer);
        return new { session_id = id, subscription_id = subscription, detached };
    }

    void ExternalChange(string id)
    {
        if (!_sessions.TryGetValue(id, out var state)) return;
        var chat = _registry.Get(id);
        if (chat == null || !Allowed(chat))
        {
            Emit(state, "session.replay_gap", new { });
            _sessions.Remove(id);
            return;
        }
        var metadata = _registry.State(id);
        state.Generation = metadata.Generation;
        Emit(state, "session.updated", new
        {
            revision = metadata.Revision, title = chat.Title, archived = chat.Archived, pinned = chat.Pinned, running = Running(id)
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _stopping.CancelAsync();
        Task[] workers;
        lock (_registry.Gate)
        {
            _registry.Changed -= ExternalChange;
            workers = _workers.ToArray();
        }
        try
        {
            if (_groups != null) await _groups.DisposeAsync();
            await Task.WhenAll(workers);
            // Unstarted work is durable and will be offered for review on the next mount.
            lock (_registry.Gate) _sessions.Clear();
        }
        finally { _stopping.Dispose(); }
    }
}
