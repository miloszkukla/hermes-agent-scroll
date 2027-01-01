using System.Text.Json;
using static Hermes.Gateway.GatewayQueueProjection;

namespace Hermes.Gateway;

public sealed partial class GatewayClient
{
    /// <summary>The owner explicitly offers atomic edits against a reviewed queue and turn.</summary>
    public bool SupportsQueueUpdates => _connection is { IsOpen: true, NativeQueue: true };

    static InvalidOperationException StaleQueue() =>
        new("The reviewed queue or running turn changed. Refresh the queue before choosing an action.");

    static NotSupportedException QueueUnsupported() =>
        new("This gateway does not support that action on the reviewed queue.");

    // A turn can finish on the wire while an earlier event is still being rendered. A queued
    // settlement has no execution generation and cannot retire the active turn.
    void ObserveQueueFence(JsonElement frame)
    {
        if (frame.String("session_id") is not { } id || !_sessions.TryGetValue(id, out var state) ||
            frame.String("replay_epoch") != state.Epoch || frame.Long("seq") is not { } seq || seq <= state.Sequence)
            return;
        var data = frame.Get("payload");
        if (frame.String("type") == "message.complete" ||
            frame.String("type") == "session.info" && data.Get("running").ValueKind == JsonValueKind.False)
        {
            var generation = frame.Long("execution_generation") ?? data.Long("execution_generation");
            if (generation > Volatile.Read(ref state.Queue.FinishedGeneration))
                Volatile.Write(ref state.Queue.FinishedGeneration, generation.Value);
        }
    }

    void CheckQueue(GatewayConnection connection, SessionState state, GatewayQueueSnapshot? reviewed = null)
    {
        if (connection != _connection || !connection.IsOpen || state.ConnectionIdentity != connection.MountIdentity ||
            _sessions.GetValueOrDefault(state.Id) != state || state.Owner.InstanceId != InstanceId ||
            state.Owner.ProfileId != ProfileId || state.RewindBaseline != null)
            throw StaleQueue();
        if (reviewed == null) return;
        if (reviewed.Connection != connection.MountIdentity || reviewed.Mount != state.Queue.Mount ||
            Volatile.Read(ref reviewed.Sent) != 0 ||
            reviewed.ExecutionGeneration < Volatile.Read(ref state.Generation) ||
            reviewed.ExecutionGeneration < Volatile.Read(ref state.IncomingGeneration) ||
            reviewed.CanControlTurn && reviewed.ExecutionGeneration <= Volatile.Read(ref state.Queue.FinishedGeneration))
            throw StaleQueue();
    }

    /// <summary>Read the native queue or main's latest mounted projection. Does not refresh the transcript.</summary>
    public async Task<GatewayQueueSnapshot> ReadQueueAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connection = Connection;
        var state = Session(sessionId);
        CheckQueue(connection, state);
        GatewayQueueSnapshot snapshot;
        if (connection.NativeQueue)
        {
            var data = await connection.RequestAsync("prompt.queue_snapshot", new { session_id = sessionId },
                cancellationToken, () => CheckQueue(connection, state)).ConfigureAwait(false);
            snapshot = state.Queue.Native(data, state.Owner, connection.MountIdentity);
        }
        else snapshot = state.Queue.Current(connection.MountIdentity, state.Id);
        cancellationToken.ThrowIfCancellationRequested();
        CheckQueue(connection, state, snapshot);
        return snapshot;
    }

    static GatewayPending WaitingRow(GatewayQueueSnapshot reviewed, string admissionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(admissionId);
        return reviewed.Queued.FirstOrDefault(row => row.AdmissionId == admissionId) ?? throw StaleQueue();
    }

    static void QueueText(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (text.Length > 256 * 1024) throw new ArgumentOutOfRangeException(nameof(text));
    }

    static string[] QueueIds(GatewayQueueSnapshot reviewed) => reviewed.Queued.Select(p => p.AdmissionId).ToArray();

    async Task<JsonElement> QueueWriteAsync(GatewayQueueSnapshot reviewed, string method, object parameters,
        CancellationToken token, string? submissionId = null)
    {
        token.ThrowIfCancellationRequested();
        var connection = Connection;
        var state = Session(reviewed.SessionId);
        CheckQueue(connection, state, reviewed);
        void SendOnce()
        {
            CheckQueue(connection, state, reviewed);
            BeforeSessionWrite(connection, state);
            if (Interlocked.Exchange(ref reviewed.Sent, 1) != 0) throw StaleQueue();
        }
        try
        {
            var reply = await connection.RequestAsync(method, parameters, token, SendOnce).ConfigureAwait(false);
            // The requested operation may itself have advanced the generation. Verify the
            // responding mount here and the operation-specific identity in the receipt.
            try { CheckQueue(connection, state); }
            catch (InvalidOperationException stale)
            {
                throw new IOException("The conversation changed while waiting for the queue reply. Check the original session before sending again.", stale);
            }
            CheckQueueReply(reply, state.Owner);
            if (reply.Get("receipt").ValueKind == JsonValueKind.Object)
                CheckQueueReply(reply.Get("receipt"), state.Owner);
            return reply;
        }
        catch (Exception problem) when (submissionId != null && problem is IOException or TimeoutException)
        {
            throw new GatewaySubmissionException(reviewed.SessionId, submissionId, problem);
        }
    }

    static void CheckQueueReply(JsonElement data, GatewayRewindOwner owner)
    {
        static bool Wrong(JsonElement value, string key, string expected) =>
            value.Get(key).ValueKind != JsonValueKind.Undefined && value.String(key) != expected;

        if (Wrong(data, "session_id", owner.SessionId) || Wrong(data, "profile_id", owner.ProfileId) ||
            Wrong(data, "instance_id", owner.InstanceId) ||
            data.Get("authority_epoch").ValueKind != JsonValueKind.Undefined && owner.AuthorityEpoch is { } epoch &&
            data.Long("authority_epoch") != epoch ||
            data.Get("ref").ValueKind != JsonValueKind.Undefined &&
            (data.Get("ref").String("profile_id") != owner.ProfileId || data.Get("ref").String("session_id") != owner.SessionId))
            throw BadQueue();
    }

    public Task<GatewayQueueUpdate> EditQueuedAsync(GatewayQueueSnapshot reviewed, string admissionId, string text,
        CancellationToken cancellationToken = default) =>
        UpdateQueueAsync(reviewed, "edit", admissionId, text, null, cancellationToken);

    /// <summary>Position is the zero-based final index among still-queued rows, excluding active steering.</summary>
    public Task<GatewayQueueUpdate> MoveQueuedAsync(GatewayQueueSnapshot reviewed, string admissionId, int position,
        CancellationToken cancellationToken = default) =>
        UpdateQueueAsync(reviewed, "move", admissionId, null, position, cancellationToken);

    public Task<GatewayQueueUpdate> RemoveQueuedAsync(GatewayQueueSnapshot reviewed, string admissionId,
        CancellationToken cancellationToken = default) =>
        UpdateQueueAsync(reviewed, "remove", admissionId, null, null, cancellationToken);

    public Task<GatewayQueueUpdate> ClearQueueAsync(GatewayQueueSnapshot reviewed,
        CancellationToken cancellationToken = default) =>
        UpdateQueueAsync(reviewed, "clear", null, null, null, cancellationToken);

    async Task<GatewayQueueUpdate> UpdateQueueAsync(GatewayQueueSnapshot reviewed, string action, string? admissionId,
        string? text, int? position, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        if (action is "edit" or "move" ? !reviewed.CanEdit : !reviewed.CanRemove) throw QueueUnsupported();
        if (reviewed.Queued.Count == 0) throw StaleQueue();
        if (action != "clear") WaitingRow(reviewed, admissionId!);
        if (action == "edit") QueueText(text!);
        if (position < 0 || position >= reviewed.Queued.Count) throw new ArgumentOutOfRangeException(nameof(position));
        var request = Guid.NewGuid().ToString("N");
        string? submission = action == "edit" ? Guid.NewGuid().ToString("N") : null;
        var before = QueueIds(reviewed);
        var data = await QueueWriteAsync(reviewed, "prompt.update_queue", new
        {
            session_id = reviewed.SessionId, action, request_id = request, expected_admission_ids = before,
            execution_generation = reviewed.ExecutionGeneration, active_admission_id = reviewed.ActiveAdmissionId,
            expected_queue_held = reviewed.QueueHeld, admission_id = admissionId, text, submission_id = submission, position
        }, token, submission).ConfigureAwait(false);
        if (data.String("session_id") != reviewed.SessionId || data.String("action") != action ||
            data.String("request_id") != request || data.Long("execution_generation") != reviewed.ExecutionGeneration)
            throw BadQueue();
        var held = Boolean(data, "queue_held");
        var expected = before.ToList();
        string[] removed = action switch { "clear" => before, "move" => [], _ => [admissionId!] };
        var receipt = submission == null ? null : NewAdmission(data.Get("receipt"), reviewed, submission);
        if (receipt == null && data.Get("receipt").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw BadQueue();
        switch (action)
        {
            case "edit": expected[expected.IndexOf(admissionId!)] = receipt!.AdmissionId; break;
            case "remove": expected.Remove(admissionId!); break;
            case "clear": expected.Clear(); break;
            case "move":
                expected.Remove(admissionId!);
                expected.Insert(position!.Value, admissionId!);
                break;
        }
        static bool Matches(JsonElement ids, IReadOnlyList<string> values) =>
            ids.ValueKind == JsonValueKind.Array && ids.GetArrayLength() == values.Count &&
            ids.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() : null).SequenceEqual(values);
        if (held != (reviewed.QueueHeld && (expected.Count != 0 || reviewed.Pending.Any(row => row.Steering))) ||
            !Matches(data.Get("admission_ids"), expected) || !Matches(data.Get("removed"), removed))
            throw BadQueue();
        return new(reviewed.SessionId, action, request, reviewed.ExecutionGeneration, held, expected.AsReadOnly(),
            Array.AsReadOnly(removed), receipt);
    }

    GatewayReceipt NewAdmission(JsonElement data, GatewayQueueSnapshot reviewed, string submission)
    {
        var receipt = ReadReceipt(data, reviewed.SessionId, submission);
        if (!ValidId(receipt.AdmissionId) || reviewed.Pending.Any(p => p.AdmissionId == receipt.AdmissionId) ||
            receipt.Status != "queued" || data.Get("outcome").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
            data.Get("execution_generation").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
            data.Get("input_id").ValueKind != JsonValueKind.Undefined && data.String("input_id") != submission ||
            data.Get("submission_id").ValueKind != JsonValueKind.Undefined && data.String("submission_id") != submission)
            throw BadQueue();
        return receipt;
    }

    /// <summary>Append only if the reviewed turn still runs or the reviewed queue remains parked.</summary>
    public Task<GatewayReceipt> EnqueueAsync(GatewayQueueSnapshot reviewed, string text,
        CancellationToken cancellationToken = default) => SubmitWaitingAsync(reviewed, null, text, cancellationToken);

    /// <summary>Replace a text-only waiting admission at the FIFO tail, as on main. For in-place edits use EditQueuedAsync.</summary>
    public Task<GatewayReceipt> ReplaceQueuedAsync(GatewayQueueSnapshot reviewed, string admissionId, string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(admissionId);
        return SubmitWaitingAsync(reviewed, admissionId, text, cancellationToken);
    }

    async Task<GatewayReceipt> SubmitWaitingAsync(GatewayQueueSnapshot reviewed, string? admissionId, string text,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        QueueText(text);
        if (admissionId == null)
        {
            if (!reviewed.CanEnqueue) throw QueueUnsupported();
        }
        else
        {
            var row = WaitingRow(reviewed, admissionId);
            if (row.AttachmentCount > 0 || !row.Controls.Contains("replace")) throw QueueUnsupported();
        }
        var submission = Guid.NewGuid().ToString("N");
        var native = reviewed.SupportsQueueUpdates;
        var data = await QueueWriteAsync(reviewed, admissionId == null ? "prompt.submit" : "prompt.replace_queued", new
        {
            session_id = reviewed.SessionId, text, submission_id = submission, admission_id = admissionId,
            queued = admissionId == null ? true : (bool?)null,
            execution_generation = native ? reviewed.ExecutionGeneration : (long?)null,
            active_admission_id = native ? reviewed.ActiveAdmissionId : null,
            expected_queue_held = native ? reviewed.QueueHeld : (bool?)null,
            expected_admission_ids = native ? QueueIds(reviewed) : null
        }, token, submission).ConfigureAwait(false);
        return NewAdmission(data, reviewed, submission);
    }

    public Task<GatewayReceipt> SteerQueuedAsync(GatewayQueueSnapshot reviewed, string admissionId,
        CancellationToken cancellationToken = default) =>
        TransferQueuedAsync(reviewed, admissionId, true, cancellationToken);

    public Task<GatewayReceipt> SendQueuedNextAsync(GatewayQueueSnapshot reviewed, string admissionId,
        CancellationToken cancellationToken = default) =>
        TransferQueuedAsync(reviewed, admissionId, false, cancellationToken);

    async Task<GatewayReceipt> TransferQueuedAsync(GatewayQueueSnapshot reviewed, string admissionId, bool steer,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        var row = WaitingRow(reviewed, admissionId);
        if (!reviewed.SupportsQueueUpdates || !row.Controls.Contains(steer ? "steer" : "send_next") ||
            (steer || reviewed.IsRunning) && !reviewed.CanControlTurn) throw QueueUnsupported();
        var data = await QueueWriteAsync(reviewed, steer ? "prompt.steer_queued" : "prompt.send_queued_next", new
        {
            session_id = reviewed.SessionId, admission_id = admissionId,
            execution_generation = reviewed.ExecutionGeneration, active_admission_id = reviewed.ActiveAdmissionId,
            expected_admission_ids = QueueIds(reviewed), expected_queue_held = reviewed.QueueHeld
        }, token).ConfigureAwait(false);
        var receipt = ReadReceipt(data, reviewed.SessionId, row.InputId, admissionId);
        if (data.Get("outcome").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
            receipt.Status is not ("queued" or "started") ||
            steer && (receipt.Status != "started" || receipt.ExecutionGeneration != reviewed.ExecutionGeneration) ||
            receipt.Status == "queued" && data.Get("execution_generation").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
            !steer && receipt.Status == "started" && !(receipt.ExecutionGeneration > reviewed.ExecutionGeneration))
            throw BadQueue();
        return receipt;
    }

    public async Task<JsonElement> ResumeQueueAsync(GatewayQueueSnapshot reviewed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        if (!reviewed.SupportsQueueUpdates || !reviewed.QueueHeld || reviewed.Queued.Count == 0) throw QueueUnsupported();
        var data = await QueueWriteAsync(reviewed, "prompt.resume_queue", new
        {
            session_id = reviewed.SessionId, execution_generation = reviewed.ExecutionGeneration,
            expected_queue_held = reviewed.QueueHeld,
            active_admission_id = reviewed.ActiveAdmissionId, expected_admission_ids = QueueIds(reviewed)
        }, cancellationToken).ConfigureAwait(false);
        return CheckedHandle(data, reviewed, resume: true);
    }

    public async Task<JsonElement> InterruptAsync(GatewayQueueSnapshot reviewed, bool holdQueue,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        if (!reviewed.CanControlTurn || holdQueue && !reviewed.SupportsQueueHold) throw QueueUnsupported();
        var data = await QueueWriteAsync(reviewed, "session.interrupt", new
        {
            session_id = reviewed.SessionId, execution_generation = reviewed.ExecutionGeneration,
            active_admission_id = reviewed.SupportsQueueUpdates ? reviewed.ActiveAdmissionId : null,
            expected_queue_held = reviewed.SupportsQueueUpdates ? reviewed.QueueHeld : (bool?)null,
            hold_queue = reviewed.SupportsQueueHold ? holdQueue : (bool?)null
        }, cancellationToken).ConfigureAwait(false);
        return CheckedHandle(data, reviewed, resume: false);
    }

    JsonElement CheckedHandle(JsonElement data, GatewayQueueSnapshot reviewed, bool resume)
    {
        var generation = data.Number("execution_generation");
        if (data.Get("ref").String("profile_id") != ProfileId || data.Get("ref").String("session_id") != reviewed.SessionId ||
            data.String("instance_id") != InstanceId || generation < reviewed.ExecutionGeneration ||
            !resume && generation != reviewed.ExecutionGeneration ||
            data.Get("hold_stored").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False or JsonValueKind.True))
            throw BadQueue();
        return data;
    }

    public async Task<JsonElement> SteerAsync(GatewayQueueSnapshot reviewed, string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        QueueText(text);
        if (!reviewed.CanControlTurn) throw QueueUnsupported();
        var response = await QueueWriteAsync(reviewed, "session.steer", new
        {
            session_id = reviewed.SessionId, text, execution_generation = reviewed.ExecutionGeneration,
            expected_queue_held = reviewed.SupportsQueueUpdates ? reviewed.QueueHeld : (bool?)null,
            active_admission_id = reviewed.SupportsQueueUpdates ? reviewed.ActiveAdmissionId : null
        }, cancellationToken).ConfigureAwait(false);
        if (response.Flag("voice_stopped") && (reviewed.SupportsQueueUpdates || response.EnumerateObject().Count() != 1) ||
            response.Get("delivered").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False))
            throw BadQueue();
        return CheckedSteer(response, text, reviewed.ExecutionGeneration);
    }
}
