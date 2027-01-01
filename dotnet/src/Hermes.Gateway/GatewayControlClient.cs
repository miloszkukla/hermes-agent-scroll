namespace Hermes.Gateway;

public sealed partial class GatewayClient
{
    /// <summary>Null until a read or event proves support, or the owner refuses the method.</summary>
    public bool? SupportsSessionControls => _connection is { IsOpen: true } owner ? Capability(owner.ControlReads) : null;

    /// <summary>Older owners can expose read-only cards. Never probe writes to discover support.</summary>
    public bool? SupportsSessionControlActions => _connection is { IsOpen: true } owner
        ? owner.ControlReads < 0 ? false : Capability(owner.ControlActions) : null;

    static bool? Capability(int value) => value switch { 1 => true, -1 => false, _ => null };

    /// <summary>The latest card projection in this mount. Null means no current snapshot.</summary>
    public GatewayControlSnapshot? CurrentControl(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var state)) return null;
        lock (state)
            return IsConnected && _sessions.GetValueOrDefault(sessionId) == state ? state.Control : null;
    }

    static InvalidOperationException StaleControl() =>
        new("The session controls changed. Refresh them before choosing an action.");

    void CheckControlTarget(GatewayConnection connection, SessionState state)
    {
        if (connection != _connection || !connection.IsOpen || _sessions.GetValueOrDefault(state.Id) != state)
            throw StaleControl();
    }

    void CheckExpected(GatewayConnection connection, SessionState state, GatewayControlSnapshot expected, long incoming)
    {
        CheckControlTarget(connection, state);
        if (!ReferenceEquals(expected, state.Control) || incoming != Interlocked.Read(ref state.ControlIncoming))
            throw StaleControl();
    }

    async Task VerifyControlAsync(GatewayConnection connection, SessionState state, GatewayControlSnapshot expected,
        long incoming, CancellationToken token)
    {
        var fresh = await FetchControlAsync(connection, state, token).ConfigureAwait(false);
        lock (state)
        {
            CheckExpected(connection, state, expected, incoming);
            if (expected.SameCards(fresh)) return;
            state.Control = fresh;
            throw StaleControl();
        }
    }

    async Task<GatewayControlSnapshot> FetchControlAsync(GatewayConnection connection, SessionState state,
        CancellationToken token)
    {
        CheckControlTarget(connection, state);
        try
        {
            var data = await connection.RequestAsync("session.control.read", new { session_id = state.Id }, token)
                .ConfigureAwait(false);
            CheckControlTarget(connection, state);
            var snapshot = GatewayControlWire.Read(data, state.Id, ProfileId);
            connection.ControlReads = 1;
            return snapshot;
        }
        catch (GatewayRpcException ex) when (ex.Code == -32601)
        {
            connection.ControlReads = -1;
            throw;
        }
    }

    /// <summary>Ask the connected owner for all three cards of a mounted session. An empty snapshot clears them.</summary>
    public async Task<GatewayControlSnapshot> ReadControlAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (sessionId.Length > 256 || sessionId.Any(char.IsControl))
            throw new ArgumentException("Invalid gateway session ID.", nameof(sessionId));
        cancellationToken.ThrowIfCancellationRequested();
        var connection = Connection;
        var state = Session(sessionId);
        await state.ControlAccess.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long version;
            lock (state) version = state.ControlVersion;
            var snapshot = await FetchControlAsync(connection, state, cancellationToken).ConfigureAwait(false);
            lock (state)
            {
                CheckControlTarget(connection, state);
                // A push received during the read wins. Revisions identify equal state, never ordering.
                if (state.ControlVersion != version) return state.Control ?? throw StaleControl();
                if (state.Control?.SameCards(snapshot) == true) return state.Control;
                return state.Control = snapshot;
            }
        }
        finally { state.ControlAccess.Release(); }
    }

    static string ActionName(GatewayControlAction action) => action switch
    {
        GatewayControlAction.GoalEdit => "goal.edit",
        GatewayControlAction.GoalPause => "goal.pause",
        GatewayControlAction.GoalResume => "goal.resume",
        GatewayControlAction.GoalClear => "goal.clear",
        GatewayControlAction.GoalUnwait => "goal.unwait",
        GatewayControlAction.SubgoalAdd => "subgoal.add",
        GatewayControlAction.SubgoalRemove => "subgoal.remove",
        GatewayControlAction.SubgoalClear => "subgoal.clear",
        GatewayControlAction.LoopPause => "loop.pause",
        GatewayControlAction.LoopResume => "loop.resume",
        GatewayControlAction.LoopStop => "loop.stop",
        GatewayControlAction.HeartbeatPause => "heartbeat.pause",
        GatewayControlAction.HeartbeatResume => "heartbeat.resume",
        GatewayControlAction.HeartbeatClear => "heartbeat.clear",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    static object ControlArguments(GatewayControlSnapshot expected, GatewayControlAction action, string? text, int? index)
    {
        if (!expected.Can(action))
            throw new InvalidOperationException("This action isn't available for the selected card.");
        if (action is GatewayControlAction.GoalEdit or GatewayControlAction.SubgoalAdd)
        {
            int limit = action == GatewayControlAction.GoalEdit ? GatewayControlWire.TextLimit : GatewayControlWire.SubgoalTextLimit;
            if (string.IsNullOrWhiteSpace(text) || !GatewayControlWire.ValidText(text, limit) || index != null)
                throw new ArgumentException($"Supply only nonempty text of up to {limit} characters.");
            var goal = expected.Goal!;
            if (action == GatewayControlAction.SubgoalAdd && goal.Subgoals.Count >= GatewayControlWire.SubgoalLimit)
                throw new InvalidOperationException("This goal has reached the subgoal limit.");
            return new { text = text.Trim(), expected_title = goal.Title, expected_created_at = goal.CreatedAt };
        }
        if (action == GatewayControlAction.SubgoalRemove)
        {
            if (text != null || index is null or < 1 || index > expected.Goal!.Subgoals.Count)
                throw new ArgumentException("Supply only a one-based subgoal index from the current goal.");
            return new { index };
        }
        if (text != null || index != null)
            throw new ArgumentException("This action does not accept text or an index.");
        return new { };
    }

    /// <summary>Use the exact snapshot the operator saw. Re-read before writing and send once.
    /// Only edits and additions accept owner-side round guards. A send directive is returned to the caller.</summary>
    public async Task<GatewayControlResult> ApplyControlAsync(GatewayControlSnapshot expected, GatewayControlAction action,
        string? text = null, int? index = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        cancellationToken.ThrowIfCancellationRequested();
        var connection = Connection;
        var state = Session(expected.SessionId);
        var name = ActionName(action);
        if (SupportsSessionControlActions == false)
            throw new NotSupportedException("The gateway does not support session control actions.");
        if (!await state.ControlAccess.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Another session control request is in progress.");

        bool submitted = false;
        try
        {
            long incoming = Interlocked.Read(ref state.ControlIncoming);
            lock (state) CheckExpected(connection, state, expected, incoming);
            var args = ControlArguments(expected, action, text, index);
            await VerifyControlAsync(connection, state, expected, incoming, cancellationToken).ConfigureAwait(false);

            var request = new { session_id = state.Id, action = name, args };
            var reply = await connection.RequestAsync("session.control", request, cancellationToken, beforeSend: () =>
            {
                lock (state)
                {
                    CheckExpected(connection, state, expected, incoming);
                    state.GoalResume = null;
                    submitted = true;
                }
            }).ConfigureAwait(false);
            var cards = GatewayControlWire.Read(reply, state.Id, ProfileId, action: true);
            var dispatch = GatewayControlWire.Dispatch(reply);
            lock (state)
            {
                CheckControlTarget(connection, state);
                if (!ReferenceEquals(state.Control, expected))
                {
                    // A change can arrive via session.control.update before this acknowledgement.
                    if (state.Control?.SameCards(cards) != true) throw StaleControl();
                    cards = state.Control;
                }
                connection.ControlActions = 1;
                state.Control = cards;
                var result = new GatewayControlResult(cards, dispatch);
                if (action == GatewayControlAction.GoalResume && GatewayControlWire.VerifiedResume(expected.Goal!, result))
                    state.GoalResume = new(result);
                return result;
            }
        }
        catch (GatewayRpcException ex) when (submitted && ex.Code == -32601)
        {
            connection.ControlActions = -1;
            throw;
        }
        catch (Exception ex) when (submitted && ex is not OutOfMemoryException)
        {
            lock (state)
                if (ReferenceEquals(state.Control, expected)) state.Control = null;
            if (ex is GatewayRpcException or OperationCanceledException) throw;
            throw new IOException("Session control outcome unconfirmed. Refresh the cards before taking another action.", ex);
        }
        finally { state.ControlAccess.Release(); }
    }

    static bool HasGoalResume(SessionState state, GatewayControlResult reviewed) =>
        !state.QueueHeld && ReferenceEquals(reviewed.Control, state.Control) &&
        state.GoalResume?.TryGetTarget(out var original) == true && ReferenceEquals(original, reviewed);

    /// <summary>True only for a verified, unused goal.resume result in this exact mount with no queue hold.</summary>
    public bool CanSubmitGoalResume(GatewayControlResult reviewed)
    {
        if (reviewed?.Control?.SessionId is not { } id || !_sessions.TryGetValue(id, out var state)) return false;
        lock (state)
            return IsConnected && _sessions.GetValueOrDefault(id) == state && HasGoalResume(state, reviewed);
    }

    /// <summary>After explicit review, send the original continuation without attachments or edits.
    /// The one use is spent as the request leaves, even if its acknowledgement is lost.</summary>
    public async Task<GatewayReceipt> SubmitGoalResumeAsync(GatewayControlResult reviewed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        cancellationToken.ThrowIfCancellationRequested();
        var connection = Connection;
        if (!CanSubmitGoalResume(reviewed)) throw StaleControl();
        var state = Session(reviewed.Control.SessionId);
        if (!await state.ControlAccess.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Another session control request is in progress.");

        var submissionId = Guid.NewGuid().ToString("N");
        bool submitted = false;
        try
        {
            long incoming = Interlocked.Read(ref state.ControlIncoming);
            lock (state) CheckExpected(connection, state, reviewed.Control, incoming);
            await VerifyControlAsync(connection, state, reviewed.Control, incoming, cancellationToken).ConfigureAwait(false);
            // runtime.describe negotiated explicit attachments. Send only the owner's unedited text
            // and its token. The display label is local, never part of the prompt.submit envelope.
            var request = new
            {
                session_id = state.Id, submission_id = submissionId, text = reviewed.Dispatch.Message,
                goal_resume = reviewed.Dispatch.GoalResume, surface = connection.Ready.Flag("reply_surface") ? "desktop" : null
            };
            var result = await connection.RequestAsync("prompt.submit", request, cancellationToken, beforeSend: () =>
            {
                lock (state)
                {
                    CheckExpected(connection, state, reviewed.Control, incoming);
                    if (!HasGoalResume(state, reviewed)) throw StaleControl();
                    BeforeSessionWrite(connection, state);
                    state.GoalResume = null;
                    submitted = true;
                }
            }).ConfigureAwait(false);
            var receipt = ReadReceipt(result, state.Id, submissionId);
            state.Advance(receipt.ExecutionGeneration, null);
            return receipt;
        }
        catch (Exception ex) when (submitted && ex is IOException or TimeoutException or InvalidDataException)
        {
            throw new GatewaySubmissionException(state.Id, submissionId, ex);
        }
        finally { state.ControlAccess.Release(); }
    }
}
