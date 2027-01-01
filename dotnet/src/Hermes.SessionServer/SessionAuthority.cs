using System.Text;
using System.Text.Json;
using Hermes.Application;
using Hermes.Core;
using Hermes.Routines;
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
    readonly bool _allowDelegation;
    readonly ApiBackgroundWorkspace? _backgroundWorkspace;
    readonly RoutineScheduler? _apiJobs;
    readonly GroupAuthority? _groups;
    readonly HashSet<Viewer> _groupViewers = [];
    readonly Dictionary<string, LiveSession> _sessions = [];
    readonly CancellationTokenSource _stopping;
    readonly HashSet<Task> _workers = [];
    int _disposed;
    internal string InstanceId { get; } = Wire.Id();
    string ProfileId => _registry.ProfileId;
    long Epoch => _registry.Epoch;

    enum QueueHold { None, Stored, Recovered }

    sealed class LiveSession(string id, long generation)
    {
        internal readonly string Id = id;
        internal string ReplayEpoch = Wire.Id();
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
        internal readonly object WorkerScope = new();
        internal readonly Dictionary<string, WorkerState> WorkerStates = [];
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
        IReadOnlyList<string>? groupProfiles, CancellationToken stopping, RoutineScheduler? apiJobs, bool allowDelegation,
        bool allowBackground)
    {
        if (registry.Host != host) throw new ArgumentException("Use the session registry belonging to this agent host.");
        if (apiJobs != null && !apiJobs.UsesDatabase(Path.Combine(host.Profile.Home, "api-routines.db")))
            throw new ArgumentException("Use the API job store belonging to this profile.", nameof(apiJobs));
        _host = host;
        _registry = registry;
        _apiJobs = approvedWorkspace == null ? apiJobs : null;
        var profiles = groupProfiles?.ToArray();
        if (profiles != null && (profiles.Length is < 2 or > 6 ||
            profiles.Distinct(StringComparer.OrdinalIgnoreCase).Count() != profiles.Length ||
            profiles.Except(host.Profile.Names(), StringComparer.Ordinal).Any()))
            throw new ArgumentException("Select two to six distinct existing local group profiles.", nameof(groupProfiles));
        if (allowBackground && (string.IsNullOrWhiteSpace(approvedWorkspace) || !LocalFilesAvailable(host) ||
            approvedWorkspace.StartsWith(@"\\", StringComparison.Ordinal) || approvedWorkspace.StartsWith("//", StringComparison.Ordinal)))
            throw new ArgumentException("Background tasks require an approved local project and the Files toolset.");
        if (approvedWorkspace != null)
        {
            _workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(approvedWorkspace));
            if (!Directory.Exists(_workspace) || new DirectoryInfo(_workspace).LinkTarget != null)
                throw new ArgumentException("Choose an existing workspace directory without a symbolic link.");
        }
        if (allowDelegation && (_workspace == null || host.Settings.SubagentLimit < 1 ||
            !host.Settings.Allows(Toolset.Delegation | Toolset.Files)))
            throw new ArgumentException("Delegation requires an approved workspace, files and delegation tools, and a positive worker limit.");
        if (allowDelegation || allowBackground) CheckReadOnlyWorkspace(host, _workspace!);
        _allowDelegation = allowDelegation;
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        try
        {
            if (allowBackground)
            {
                try { _backgroundWorkspace = new ApiBackgroundWorkspace(host.Profile, _workspace!); }
                catch (InvalidOperationException)
                {
                    throw new ArgumentException("Choose an accessible local project for background tasks.", nameof(approvedWorkspace));
                }
            }
            if (profiles != null)
                _groups = new GroupAuthority(host, registry, profiles, GroupChanged, _stopping.Token);
        }
        catch
        {
            _backgroundWorkspace?.Dispose();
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

    // The operator owns the pause. A viewer can release a reviewed queue only
    // after that pause ends. Preserve a hold the viewer had already requested.
    void ObservePause()
    {
        if (_groups?.HasWaitingInputs != true && !_sessions.Values.Any(s => !s.Held && s.Pending.Count != 0)) return;
        if (!_host.Pause.IsPaused) return;
        foreach (var state in _sessions.Values)
        {
            if (state.Held || state.Pending.Count == 0) continue;
            state.Hold = QueueHold.Recovered;
            PublishPending(state);
        }
        _groups?.HoldQueues();
    }

    void RequireDispatch()
    {
        if (_host.Pause.IsPaused) throw new RpcFault("dispatch_paused");
    }

    internal object Dispatch(Viewer viewer, string method, JsonElement p)
    {
        lock (_registry.Gate)
        {
            CheckProfile(p);
            if (method == "prompt.btw") return AskSide(viewer, p);
            if (method is "prompt.background" or "prompt.cancel_background")
            {
                if (_backgroundWorkspace == null) throw new RpcFault("unknown_method", -32601);
                return method == "prompt.background" ? Background(viewer, p) : CancelBackground(viewer, p);
            }
            ObservePause();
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
                    capabilities = Capabilities(),
                    session_create = new
                    {
                        sources = new[] { "gui", "cli", "tui", "oneshot" },
                        parameters = new[] { "request_id", "source", "cwd", "title", "model", "create_only" }
                    }
                },
                "session.create" => Create(viewer, p),
                "inbox.list" => Inbox(p),
                "inbox.read" => ReadInbox(p),
                "session.list" => List(p),
                "session.resume" => Resume(viewer, p),
                "session.detach" => Detach(viewer, p),
                "session.info" => Info(Find(p.Require("session_id"))),
                "session.events.since" => Replay(p),
                "session.mutate" => Mutate(viewer, p),
                "session.interrupt" => Interrupt(viewer, p),
                "session.steer" => Steer(viewer, p),
                "subagent.list" or "subagent.tail" or "subagent.steer" or "subagent.interrupt" =>
                    Subagent(viewer, method, p),
                "prompt.submit" => Submit(viewer, p),
                "prompt.queue_snapshot" => QueueSnapshot(viewer, p),
                "prompt.update_queue" => UpdateQueue(viewer, p),
                "prompt.receipt" => CheckReceipt(p),
                "prompt.resolve_unknown" => ResolveUnknown(viewer, p),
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

    IEnumerable<string> Capabilities()
    {
        yield return "session-list-picker-v1";
        yield return "dotnet-session-selection-v1";
        yield return "session-transcript-v1";
        yield return "dotnet-session-btw-v1";
        if (_backgroundWorkspace != null)
        {
            yield return "dotnet-session-background-v1";
            yield return "dotnet-session-review-v1";
        }
        yield return "dotnet-session-queue-v1";
        yield return "dotnet-session-discard-v1";
        yield return "dotnet-session-rewind-v1";
        if (_allowDelegation) yield return "dotnet-session-subagents-v1";
        yield return "dotnet-session-context-budget-v1";
        if (_apiJobs != null) yield return "dotnet-session-inbox-v1";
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
            foreach (var state in _sessions.Values)
                if (state.Subscriptions.Remove(viewer)) StopSide(state.Id, viewer);
        }
    }

    object Detach(Viewer viewer, JsonElement p)
    {
        var id = p.Require("session_id");
        var subscription = p.Require("subscription_id");
        var detached = _sessions.TryGetValue(id, out var state) &&
            state.Subscriptions.GetValueOrDefault(viewer) == subscription && state.Subscriptions.Remove(viewer);
        if (detached) StopSide(id, viewer);
        return new { session_id = id, subscription_id = subscription, detached };
    }

    void ExternalChange(string id)
    {
        if (!_sessions.TryGetValue(id, out var state)) return;
        var chat = _registry.Get(id);
        if (chat == null || !Allowed(chat))
        {
            StopSide(id);
            Emit(state, "session.replay_gap", new { });
            _sessions.Remove(id);
            return;
        }
        if (chat.Archived) StopSide(id);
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
            workers = [.. _workers, .. _sideQuestions.Values.Select(side => side.Completion),
                .. _background.Values.Select(side => side.Completion)];
        }
        try
        {
            if (_groups != null) await _groups.DisposeAsync();
            await Task.WhenAll(workers);
            // Unstarted work is durable and will be offered for review on the next mount.
            lock (_registry.Gate) _sessions.Clear();
        }
        finally
        {
            _backgroundWorkspace?.Dispose();
            _stopping.Dispose();
        }
    }
}
