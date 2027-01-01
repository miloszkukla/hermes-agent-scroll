using System.Text;
using System.Text.Json;
using Hermes.Application;
using Hermes.Storage;

namespace Hermes.SessionServer;

internal sealed partial class SessionAuthority
{
    static void CheckDelegationWorkspace(AgentHost host, string workspace)
    {
        static bool Contains(string root, string path) =>
            path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        var profiles = Path.Combine(host.Profile.Root, "profiles");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var directory = new DirectoryInfo(workspace);
        if (directory.Parent == null || Contains(workspace, home) || Contains(workspace, profiles) || Contains(profiles, workspace))
            throw new ArgumentException("Select a project directory outside the profiles store for read-only delegation.");
        for (var entry = directory; entry != null; entry = entry.Parent)
            if (entry.LinkTarget != null || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("Choose a delegation workspace without linked path components.");
    }

    // A worker belongs to one admitted parent turn. A session ID, a previous generation
    // or an outcome row alone must never grant control of an in-process worker.
    bool Active(LiveSession state, Turn turn) =>
        !_stopping.IsCancellationRequested && ReferenceEquals(state.Current, turn) &&
        state.Id == turn.Receipt.SessionId && state.Generation == turn.Receipt.Generation &&
        turn.Cancel is { IsCancellationRequested: false } && _sessions.GetValueOrDefault(state.Id) == state &&
        _registry.Get(state.Id) is { Archived: false } chat && Allowed(chat);

    IReadOnlyList<DelegatedWorker> LiveWorkers(LiveSession state) =>
        state.Current is { } turn && Active(state, turn)
            ? _host.Workers(state.Id, turn.WorkerScope)
                .Where(w => w.SessionId == state.Id && w.State is WorkerState.Running or WorkerState.Stopping).ToArray()
            : [];

    static string ChildId(string id) => "worker-" + id;

    static object WorkerRow(LiveSession state, DelegatedWorker worker) => new
    {
        subagent_id = worker.Id, child_session_id = ChildId(worker.Id), parent_id = state.Id,
        execution_generation = state.Generation, delegation_id = worker.BatchId, task_index = worker.Index - 1,
        depth = 1, goal = "", model = worker.Model.Length <= 1024 ? worker.Model : null,
        started_at = Wire.Seconds(worker.StartedAt),
        status = worker.State switch
        {
            WorkerState.Running or WorkerState.Stopping => "running",
            WorkerState.Completed => "completed",
            WorkerState.Cancelled => "interrupted",
            _ => "failed"
        },
        tool_count = worker.ToolCount,
        last_tool = worker.LastTool is "read_file" or "search_files" or "todo_list" ? worker.LastTool : null,
        accepting_steer = worker.State == WorkerState.Running && worker.CanSteer
    };

    // The host queues observer notifications outside its worker lock. Never let a
    // delayed callback publish a previous turn under the next admission or epoch.
    void WorkerChanged(LiveSession state, Turn turn, DelegatedWorker worker)
    {
        lock (_registry.Gate)
        {
            if (!_allowDelegation || state.Id != worker.SessionId || !Active(state, turn)) return;
            bool known = turn.WorkerStates.TryGetValue(worker.Id, out var previous);
            if (known && previous is not (WorkerState.Running or WorkerState.Stopping)) return;
            turn.WorkerStates[worker.Id] = worker.State;
            bool terminal = worker.State is not (WorkerState.Running or WorkerState.Stopping);
            if (!known && terminal)
                Emit(state, "subagent.start", WorkerRow(state, worker with
                {
                    State = WorkerState.Running, CanSteer = false, ToolCount = 0, LastTool = null
                }));
            var kind = terminal ? "subagent.complete" : known ? "subagent.progress" : "subagent.start";
            Emit(state, kind, WorkerRow(state, worker));
        }
    }

    object Subagent(Viewer viewer, string method, JsonElement p)
    {
        var state = Mounted(viewer, p.Require("session_id"));
        if (!_allowDelegation) throw new RpcFault("unknown_method", -32601);
        if (method == "subagent.list")
        {
            p.Allow("profile", "session_id");
            return Subagents(state);
        }
        var worker = p.Require("subagent_id");
        if (method == "subagent.tail")
        {
            p.Allow("profile", "session_id", "subagent_id");
            var active = LiveWorkers(state).FirstOrDefault(w => w.Id == worker);
            // Only the runtime's bounded, fixed activity descriptions. No model deltas,
            // command text, tool arguments, file names or child reasoning.
            var text = active == null ? "" : string.Join('\n', active.Activity.Select(item => item.Text));
            const int limit = 16_384;
            var truncated = Encoding.UTF8.GetByteCount(text) > limit;
            if (truncated)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                var start = bytes.Length - limit;
                while ((bytes[start] & 0xC0) == 0x80) start++;
                text = Encoding.UTF8.GetString(bytes.AsSpan(start));
            }
            return new { subagent_id = worker, available = active != null, text, truncated };
        }
        long? generation = p.TryGetProperty("execution_generation", out _) ? p.Number("execution_generation") : null;
        if (method == "subagent.steer") return SteerWorker(state, worker, generation, p);
        p.Allow("profile", "session_id", "subagent_id", "execution_generation");
        if (generation != null && generation != state.Generation) throw new RpcFault("generation_conflict");
        var found = state.Current is { } turn && Active(state, turn) &&
            _host.CancelWorker(state.Id, worker, turn.WorkerScope);
        return new { subagent_id = worker, found };
    }

    object SteerWorker(LiveSession state, string worker, long? generation, JsonElement p)
    {
        p.Allow("profile", "session_id", "subagent_id", "execution_generation", "text", "request_id");
        var text = p.Require("text", 4000);
        if (Encoding.UTF8.GetByteCount(text) > 8192 || WorkspaceReferences.HasHiddenControls(text))
            throw new RpcFault("invalid_params");
        var request = p.TryGetProperty("request_id", out _) ? p.Require("request_id") : null;
        var id = state.Id;
        var signature = Wire.Digest(new { subagent_steer = id, worker, generation, text });
        object Answer(string status) => new { status, subagent_id = worker, text };
        if (request != null && _registry.PreviousEdit(id, request, signature) is { } prior)
            return Answer(prior.Require("status"));
        if (generation != null && generation != state.Generation) throw new RpcFault("generation_conflict");
        RequireDispatch();
        if (state.Current is not { } turn || !LiveWorkers(state).Any(w => w.Id == worker && w.CanSteer))
            return Answer("rejected");
        if (request != null) _registry.RememberEdit(id, request, signature);
        var queued = _host.TrySteerWorker(id, worker, text, out _, turn.WorkerScope);
        var status = queued ? "queued" : "rejected";
        if (request != null) _registry.FinishWorkerSteer(id, request, status);
        return Answer(status);
    }

    object Subagents(LiveSession state)
    {
        var id = state.Id;
        // A terminal result commits before the runtime retires its live handle.
        // Sample handles first so that a worker finishing mid-read cannot disappear.
        var handles = LiveWorkers(state);
        var stored = _host.Store.ApiWorkers(id, _workspace);
        var running = stored.Where(w => w.Status == WorkerStatus.Running).Select(w => w.Id).ToHashSet();
        var live = handles.Where(w => running.Contains(w.Id)).Select(w => WorkerRow(state, w)).ToArray();
        var outcomes = stored.Where(w => w.Status != WorkerStatus.Running).OrderBy(w => w.FinishedAt ?? w.StartedAt)
            .Select(w => new
            {
                delegation_id = w.BatchId, task_index = w.Number - 1,
                subagent_id = w.Id, child_session_id = ChildId(w.Id),
                status = w.Status switch
                {
                    WorkerStatus.Completed => "completed",
                    WorkerStatus.Cancelled or WorkerStatus.Interrupted => "interrupted",
                    _ => "failed"
                }
            }).ToArray();
        // Native workers run inline within the parent. There are no independent
        // background delegation failures to offer for a retry.
        return new
        {
            session_id = id, execution_generation = state.Generation, subagents = live,
            delegations = Array.Empty<object>(), outcomes
        };
    }

    object SubagentTranscript(LiveSession state, string worker, string order, string? cursor)
    {
        var id = state.Id;
        var active = LiveWorkers(state).Any(w => w.Id == worker);
        var result = _host.Store.ApiWorker(id, _workspace, worker);
        var running = result?.Status == WorkerStatus.Running && active;
        if (result == null || (result.Status == WorkerStatus.Running && !running))
            return new
            {
                session_id = id, subagent_id = worker, available = false, running = false, child_session_id = (string?)null,
                rows = Array.Empty<object>(), next_cursor = (string?)null, reset = true
            };

        // A virtual child has at most one row, published only when a final finding
        // was safely saved. Its cursor can be polled while the worker is running.
        var key = Wire.Digest(new { ProfileId, id, order, subagent_id = worker });
        var start = Cursor(0, key);
        var end = Cursor(1, key);
        if (cursor != null && cursor != start && cursor != end) throw new RpcFault("invalid_params");
        var rows = new List<object>();
        var summary = result.Status == WorkerStatus.Completed ? result.Summary : null;
        if (summary != null && cursor != end)
            rows.Add(new
            {
                row_kind = "message", row_id = 1L, role = "assistant", text = summary,
                timestamp = Wire.Seconds(result.FinishedAt ?? result.StartedAt)
            });
        return new
        {
            session_id = id, subagent_id = worker, available = true, running, child_session_id = ChildId(worker),
            rows, next_cursor = order == "latest" ? null : summary == null ? start : end,
            reset = cursor == null || (cursor == end && summary == null)
        };
    }
}
