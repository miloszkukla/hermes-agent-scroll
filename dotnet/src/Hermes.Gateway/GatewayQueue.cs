using System.Text.Json;

namespace Hermes.Gateway;

/// <summary>A single-use review of the visible waiting rows and the exact running parent turn.</summary>
public sealed class GatewayQueueSnapshot
{
    internal GatewayQueueSnapshot(string sessionId, string? source, long generation, bool running, bool held,
        string? active, IReadOnlyList<GatewayPending> pending, bool native, bool holds, object mount, object connection)
    {
        SessionId = sessionId;
        Source = source;
        ExecutionGeneration = generation;
        IsRunning = running;
        QueueHeld = held;
        ActiveAdmissionId = active;
        // A lost execution is acknowledged only through a complete discard review.
        if (pending.Any(row => row.Status == "unknown"))
        {
            pending = Array.AsReadOnly(pending.Select(row => row with { Controls = [] }).ToArray());
            native = holds = false;
        }
        Pending = pending;
        Queued = Array.AsReadOnly(pending.Where(item => item.Status == "queued" && !item.Steering).ToArray());
        SupportsQueueUpdates = native;
        SupportsQueueHold = holds;
        Mount = mount;
        Connection = connection;
    }

    internal object Mount { get; }
    internal object Connection { get; }
    internal int Sent;

    public string SessionId { get; }
    public string? Source { get; }
    public long ExecutionGeneration { get; }
    public bool IsRunning { get; }
    public bool QueueHeld { get; }
    public string? ActiveAdmissionId { get; }
    public IReadOnlyList<GatewayPending> Pending { get; }
    public IReadOnlyList<GatewayPending> Queued { get; }
    public bool SupportsQueueUpdates { get; }
    public bool SupportsQueueHold { get; }
    public bool CanControlTurn => IsRunning && ActiveAdmissionId != null;
    public bool CanEdit => SupportsQueueUpdates && Source is "cli" or "gui" or "tui";
    public bool CanRemove => CanEdit || SupportsQueueUpdates && Source is "api" or "oneshot";
    public bool CanEnqueue => SupportsQueueUpdates && (CanControlTurn || QueueHeld) &&
        Pending.Count(item => item.Status == "queued" || item.Steering) < 12;
}

public sealed record GatewayQueueUpdate(string SessionId, string Action, string RequestId, long ExecutionGeneration,
    bool QueueHeld, IReadOnlyList<string> AdmissionIds, IReadOnlyList<string> Removed, GatewayReceipt? Receipt);

// Main does not serve a pending queue in session.info RPC replies. Its session.info events and
// the mounted resume are authoritative. Reading this projection must never remount the viewer.
internal sealed class GatewayQueueProjection(GatewaySnapshot snapshot)
{
    internal readonly object Mount = new();
    internal long FinishedGeneration = -1;
    readonly string? _source = snapshot.Info.String("source");
    IReadOnlyList<GatewayPending> _pending = Freeze(snapshot.Pending);
    bool _valid;
    bool _running = snapshot.IsRunning;
    bool _held = snapshot.QueueHeld;
    bool _holds;
    long _generation = snapshot.ExecutionGeneration;

    static IReadOnlyList<GatewayPending> Freeze(IEnumerable<GatewayPending> pending) =>
        Array.AsReadOnly(pending.Select(row => row with { Controls = Array.AsReadOnly(row.Controls.ToArray()) }).ToArray());

    static bool InScope(JsonElement root, GatewayRewindOwner owner, bool required = false) =>
        root.Items("pending").All(row => !required && row.Get("ref").ValueKind == JsonValueKind.Undefined ||
            row.Get("ref").String("profile_id") == owner.ProfileId && row.Get("ref").String("session_id") == owner.SessionId);

    internal void Initialize(JsonElement root, GatewayRewindOwner owner)
    {
        _valid = InScope(root, owner);
        _holds = root.Get("queue_held").ValueKind is JsonValueKind.True or JsonValueKind.False;
    }

    internal void Refresh(GatewayDiscardSnapshot snapshot)
    {
        lock (this)
        {
            if (_generation > snapshot.ExecutionGeneration) throw GatewayDiscardWire.Stale();
            _generation = snapshot.ExecutionGeneration;
            _pending = snapshot.Pending;
            _running = false;
            _held = snapshot.QueueHeld;
            _valid = _holds = true;
        }
    }

    internal void Observe(GatewayEvent item, GatewayRewindOwner owner)
    {
        if (item.Type is not ("session.info" or "message.start" or "message.complete")) return;
        lock (this)
        {
            if (item.ExecutionGeneration < _generation) return;
            if (item.ExecutionGeneration > _generation)
            {
                _generation = item.ExecutionGeneration.Value;
                _pending = Freeze(_pending.Where(row => row.Status == "queued"));
                _running = false;
            }
            if (item.Type == "session.info")
            {
                if (item.Pending != null)
                {
                    _valid = InScope(item.Payload, owner);
                    _pending = Freeze(item.Pending);
                }
                if (item.QueueHeld is { } held)
                {
                    _held = held;
                    _holds = true;
                }
                if (item.Payload.Get("running").ValueKind is JsonValueKind.True or JsonValueKind.False)
                    _running = item.Payload.Flag("running");
            }
            else if (item.Type == "message.start")
            {
                _running = true;
                if (item.ReceiptId != null)
                    _pending = Freeze(_pending.Select(row => row.AdmissionId == item.ReceiptId
                        ? row with { Status = "started", ExecutionGeneration = _generation, Controls = [] } : row));
            }
            else
            {
                if (item.ReceiptId != null)
                    _pending = Freeze(_pending.Where(row => row.AdmissionId != item.ReceiptId));
                if (!item.IsQueueSettlement) _running = false;
            }
        }
    }

    internal GatewayQueueSnapshot Current(object connection, string sessionId)
    {
        lock (this)
        {
            if (!_valid) throw BadQueue();
            var active = _pending.Where(row => row.Status == "started" && !row.Steering).ToArray();
            if (active.Length > 1 || _pending.DistinctBy(row => row.AdmissionId).Count() != _pending.Count ||
                _pending.Any(row => !ValidId(row.AdmissionId)))
                throw BadQueue();
            var id = _running && active.Length == 1 && active[0].ExecutionGeneration == _generation
                ? active[0].AdmissionId : null;
            return new(sessionId, _source, _generation, _running, _held, id, _pending, false, _holds, Mount, connection);
        }
    }

    internal static InvalidDataException BadQueue() =>
        new("The gateway returned inconsistent queue data. Refresh the session before continuing.");

    internal static bool ValidId(string? value) =>
        value is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    internal static bool Boolean(JsonElement data, string key) =>
        data.Get(key).ValueKind is JsonValueKind.True or JsonValueKind.False ? data.Flag(key) : throw BadQueue();

    internal GatewayQueueSnapshot Native(JsonElement data, GatewayRewindOwner owner, object connection)
    {
        var running = Boolean(data, "running");
        var held = Boolean(data, "queue_held");
        var generation = data.Number("execution_generation");
        var active = data.String("active_admission_id");
        var source = data.Require("source");
        var rows = data.Get("pending");
        if (data.Items("pending").Any(p => p.String("status") == "unknown"))
        {
            if (running || data.Get("active_admission_id").ValueKind != JsonValueKind.Null ||
                data.String("session_id") != owner.SessionId || data.String("profile_id") != owner.ProfileId ||
                data.Long("authority_epoch") != owner.AuthorityEpoch || !ValidId(source) ||
                _source != null && _source != source) throw BadQueue();
            var blocked = GatewayDiscardWire.Rows(data, owner, native: true);
            return new(owner.SessionId, source, generation, false, held, null, Freeze(blocked), false, false, Mount, connection);
        }
        if (data.String("session_id") != owner.SessionId || data.String("profile_id") != owner.ProfileId ||
            !ValidId(source) || _source != null && _source != source ||
            data.Get("active_admission_id").ValueKind is not (JsonValueKind.String or JsonValueKind.Null or JsonValueKind.Undefined) ||
            active != null && (!running || !ValidId(active)) ||
            rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > (active == null ? 12 : 13) ||
            !InScope(data, owner, required: true)) throw BadQueue();
        var pending = GatewayJson.Pending(data);
        if (rows.GetArrayLength() != pending.Length || pending.DistinctBy(p => p.AdmissionId).Count() != pending.Length ||
            pending.DistinctBy(p => p.InputId).Count() != pending.Length) throw BadQueue();
        string? started = null;
        for (int i = 0; i < pending.Length; i++)
        {
            var row = pending[i];
            var wire = rows[i];
            if (!ValidId(row.AdmissionId) || !ValidId(row.InputId) || row.AttachmentCount is not (>= 0 and <= 5) ||
                wire.String("text") is not { Length: <= 262144 } || row.Status is not ("started" or "queued") ||
                Boolean(wire, "steering") && row.Status != "started" ||
                wire.Get("controls").ValueKind != JsonValueKind.Array ||
                wire.Get("controls").GetArrayLength() != row.Controls.Distinct().Count() ||
                row.Controls.Any(c => c is not ("steer" or "replace" or "send_next")) ||
                row.AttachmentCount > 0 && row.Controls.Any(c => c != "send_next") ||
                row.Status == "queued" && wire.Get("execution_generation").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
                row.Status == "started" && (row.ExecutionGeneration != generation || row.Controls.Count != 0))
                throw BadQueue();
            if (row.Status != "started" || row.Steering) continue;
            if (i != 0) throw BadQueue();
            started = row.AdmissionId;
        }
        if (started != active || active == null && pending.Any(row => row.Steering)) throw BadQueue();
        return new(owner.SessionId, source, generation, running, held, active, Freeze(pending), true, true, Mount, connection);
    }
}
