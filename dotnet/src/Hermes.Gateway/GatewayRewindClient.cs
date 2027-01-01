using System.Collections.Concurrent;
using System.Text.Json;

namespace Hermes.Gateway;

public sealed partial class GatewayClient
{
    readonly ConcurrentDictionary<string, GatewayRewind> _rewinds = new();

    static InvalidOperationException StaleRewind() =>
        new("The selected turn or its gateway owner changed. Refresh the conversation and select the turn again.");

    static InvalidOperationException UnresolvedEdit() =>
        new("A session edit is unresolved. Reconcile the original request before choosing a different edit.");

    GatewayRewindOwner RewindOwner(JsonElement data)
    {
        var id = data.Require("session_id");
        return new(id, data.String("stored_session_id") ?? id, ProfileId!, data.Get("info").String("profile_name"),
            InstanceId!, ConnectionScope, data.Long("authority_epoch"));
    }

    /// <summary>Returns the original unresolved selection. A reconnect never confirms or replays it.</summary>
    public GatewayRewind? PendingRewind(string sessionId) => _rewinds.GetValueOrDefault(sessionId);

    void ForgetRewind(string id)
    {
        if (_rewinds.TryRemove(id, out var item))
            Volatile.Write(ref item.Outstanding, false);
    }

    void InvalidateEdits(string id)
    {
        ForgetRewind(id);
        _edits.TryRemove(id, out _);
        if (_sessions.TryGetValue(id, out var state))
        {
            Interlocked.Exchange(ref state.RewindMount, new object());
            state.RewindBaseline = null;
        }
    }

    void InvalidateEdits()
    {
        foreach (var id in _sessions.Keys) InvalidateEdits(id);
        foreach (var id in _rewinds.Keys) ForgetRewind(id);
        _edits.Clear();
    }

    void CheckRewindOwner(GatewayConnection connection, SessionState state, GatewayRewindOwner owner)
    {
        if (connection != _connection || !connection.IsOpen || _sessions.GetValueOrDefault(state.Id) != state ||
            owner != state.Owner || owner.ProfileId != ProfileId || owner.InstanceId != InstanceId || owner.Scope != ConnectionScope)
            throw StaleRewind();
    }

    void BeforeSessionWrite(GatewayConnection connection, SessionState state)
    {
        lock (state)
        {
            if (connection != _connection || _sessions.GetValueOrDefault(state.Id) != state) throw StaleRewind();
            if (_rewinds.ContainsKey(state.Id)) throw UnresolvedEdit();
            state.RewindMount = new object();
        }
    }

    // The reader can see a new admission or revision before its event reaches the UI worker.
    // Invalidate only the unsent selection here. An outstanding request retains its original fences.
    void ObserveRewindFence(JsonElement frame)
    {
        if (frame.String("session_id") is not { } id || !_sessions.TryGetValue(id, out var state) ||
            frame.String("replay_epoch") == state.Epoch && frame.Long("seq") <= state.Sequence) return;
        var data = frame.Get("payload");
        if (frame.String("type") != "session.info" || data.Long("revision") > state.Revision ||
            frame.Long("execution_generation") > state.Generation || data.Long("execution_generation") > state.Generation ||
            data.Flag("running") || data.Flag("queue_held") || data.Items("pending").Any())
            Interlocked.Exchange(ref state.RewindMount, new object());
    }

    // Some owners include the removed prompt in this event. Never dispatch it as chat output.
    // Replace the viewer's transcript only after the owner confirms the post-cut fences.
    static bool ObserveRewind(SessionState state, GatewayEvent item)
    {
        var data = item.Payload;
        if (item.Sequence is not > 0 || item.ReplayEpoch == null ||
            item.ReplayEpoch == state.Epoch && item.Sequence <= state.Sequence) return false;
        if (data.String("session_id") != state.Id ||
            data.String("profile_id") is { } profile && profile != state.Owner.ProfileId ||
            data.Long("execution_generation") is { } generation && generation != item.ExecutionGeneration ||
            data.Long("revision") is not > 0 || item.ExecutionGeneration is not > 0 ||
            data.Long("revision") < state.Revision || item.ExecutionGeneration < state.Generation)
        {
            if (item.ReplayEpoch == state.Epoch && item.Sequence == state.Sequence + 1) state.Sequence++;
            return false;
        }
        state.RewindBaseline = (data.Number("revision"), item.ExecutionGeneration.Value, item.ReplayEpoch, item.Sequence.Value);
        Interlocked.Exchange(ref state.RewindMount, new object());
        lock (state) state.History?.Invalidate();
        return true;
    }

    void ValidateRewindSnapshot(GatewayRewindOwner owner, JsonElement data, long revision, long generation,
        string epoch, long sequence)
    {
        GatewayRewindWire.Unique(data);
        var info = data.Get("info");
        GatewayRewindWire.Unique(info);
        if (RewindOwner(data) != owner || data.Get("profile_id").ValueKind != JsonValueKind.Undefined &&
            data.String("profile_id") != owner.ProfileId || info.String("profile_id") != owner.ProfileId ||
            data.Get("instance_id").ValueKind != JsonValueKind.Undefined && data.String("instance_id") != owner.InstanceId ||
            data.Get("stored_session_id").ValueKind != JsonValueKind.Undefined && data.String("stored_session_id") != owner.StoredId ||
            info.Get("profile_name").ValueKind != JsonValueKind.Undefined && info.String("profile_name") == null ||
            data.Get("authority_epoch").ValueKind != JsonValueKind.Undefined && data.Long("authority_epoch") is not >= 0)
        {
            InvalidateEdits(owner.SessionId);
            throw new InvalidDataException("This rewind belongs to another gateway owner or session.");
        }
        if (data.Number("revision") < revision || data.Number("execution_generation") < generation ||
            data.String("replay_epoch") == epoch && data.Number("last_sequence") < sequence ||
            data.Long("revision") == long.MaxValue || data.Long("execution_generation") == long.MaxValue ||
            data.Get("messages").ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The gateway has not supplied a current rewind snapshot.");
    }

    /// <summary>Read the current complete transcript and select a saved user turn without changing it.
    /// Positive ordinals count from the newest prompt, negative ordinals from the oldest.</summary>
    public async Task<GatewayRewind?> PrepareRewindAsync(string sessionId, int turnsBack = 1, long? targetMessageId = null,
        CancellationToken cancellationToken = default, Action<GatewaySnapshot>? beforeEvents = null)
    {
        if (targetMessageId is <= 0) throw new ArgumentOutOfRangeException(nameof(targetMessageId));
        if (targetMessageId.HasValue && turnsBack != 1)
            throw new ArgumentException("Choose a message ID or a turn number.", nameof(turnsBack));
        if (turnsBack == 0) return null;
        var list = await ReadRewindsAsync(sessionId, targetMessageId.HasValue ? null : turnsBack, targetMessageId,
            cancellationToken, beforeEvents).ConfigureAwait(false);
        return list.FirstOrDefault();
    }

    /// <summary>At most 200 recent complete text prompts, newest first. Each handle names one explicit row.</summary>
    public Task<IReadOnlyList<GatewayRewind>> PrepareRewindsAsync(string sessionId,
        CancellationToken cancellationToken = default, Action<GatewaySnapshot>? beforeEvents = null) =>
        ReadRewindsAsync(sessionId, null, null, cancellationToken, beforeEvents);

    async Task<IReadOnlyList<GatewayRewind>> ReadRewindsAsync(string id, int? turnsBack, long? targetId,
        CancellationToken token, Action<GatewaySnapshot>? beforeEvents)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var connection = Connection;
        await _projection.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var state = Session(id);
            var owner = state.Owner;
            CheckRewindOwner(connection, state, owner);
            if (_rewinds.TryGetValue(id, out var pending))
            {
                if (pending.Owner != owner) throw StaleRewind();
                if (turnsBack.HasValue ? pending.RequestedTurns == turnsBack :
                    pending.RequestedTurns == null && pending.TargetMessageId == targetId)
                    return [pending];
                throw UnresolvedEdit();
            }
            if (_edits.ContainsKey(id)) throw UnresolvedEdit();
            if (owner.ProfileName is { } profile && (profile.Length is 0 or > 128 ||
                profile.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')) || profile is "." or ".."))
                throw StaleRewind();

            Interlocked.Exchange(ref state.RewindMount, new object());
            var raw = await connection.RequestAsync("session.resume", new
            {
                session_id = id, source = "desktop", profile = owner.ProfileName
            }, token).ConfigureAwait(false);
            CheckRewindOwner(connection, state, owner);
            ValidateRewindSnapshot(owner, raw, state.Revision, state.Generation, state.Epoch, state.Sequence);
            if (raw.Flag("messages_omitted"))
                throw new InvalidOperationException("The owner cannot supply this conversation in a full rewind snapshot.");
            var snapshot = await InstallAsync(connection, raw, token).ConfigureAwait(false);
            var mounted = Session(id);
            beforeEvents?.Invoke(snapshot);
            return GatewayRewindWire.Select(raw, owner, mounted.RewindMount, turnsBack, targetId);
        }
        finally { _projection.Release(); }
    }

    /// <summary>Confirm this selection once. An explicit retry uses the original fences until receipt,
    /// then reads only the refreshed snapshot. This never submits the recovered text.</summary>
    public async Task<GatewayRewindResult> RewindAsync(GatewayRewind selection,
        CancellationToken cancellationToken = default, Action<GatewaySnapshot>? beforeEvents = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var connection = Connection;
        if (Interlocked.Exchange(ref selection.InFlight, 1) != 0)
            throw new InvalidOperationException("This rewind is already in progress.");
        try
        {
            await _projection.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var state = Session(selection.SessionId);
                CheckRewindSelection(connection, state, selection);
                if (!selection.Committed)
                    await CommitRewindAsync(connection, state, selection, cancellationToken).ConfigureAwait(false);

                CheckRewindSelection(connection, state, selection);
                var raw = await connection.RequestAsync("session.resume", new
                {
                    session_id = state.Id, source = "desktop", profile = selection.Owner.ProfileName
                }, cancellationToken).ConfigureAwait(false);
                CheckRewindSelection(connection, state, selection);
                ValidateRewindSnapshot(selection.Owner, raw, Math.Max(state.Revision, selection.Revision + 1),
                    Math.Max(state.Generation, selection.ExecutionGeneration + 1), state.Epoch, state.Sequence);
                if (raw.Flag("messages_omitted") || raw.Items("messages").Any(r => r.Long("row_id") == selection.TargetMessageId))
                    throw new InvalidDataException("The gateway has not confirmed the rewound transcript.");
                var snapshot = await InstallAsync(connection, raw, cancellationToken, rewound: true).ConfigureAwait(false);
                beforeEvents?.Invoke(snapshot);
                ForgetRewind(state.Id);
                return new(snapshot, selection.Text, selection.Count, selection.TargetMessageId);
            }
            finally { _projection.Release(); }
        }
        finally { Volatile.Write(ref selection.InFlight, 0); }
    }

    void CheckRewindSelection(GatewayConnection connection, SessionState state, GatewayRewind selection)
    {
        CheckRewindOwner(connection, state, selection.Owner);
        if (_edits.ContainsKey(state.Id)) throw UnresolvedEdit();
        if (_rewinds.TryGetValue(state.Id, out var pending))
        {
            if (!ReferenceEquals(selection, pending)) throw UnresolvedEdit();
            return;
        }
        if (selection.Pending || selection.Committed || state.Revision != selection.Revision ||
            state.Generation != selection.ExecutionGeneration || !ReferenceEquals(state.RewindMount, selection.Mount))
            throw StaleRewind();
    }

    async Task CommitRewindAsync(GatewayConnection connection, SessionState state, GatewayRewind selection,
        CancellationToken token)
    {
        var request = new
        {
            session_id = state.Id, profile = selection.Owner.ProfileName, request_id = selection.RequestId,
            operation = "rewind", payload = new { target_message_id = selection.TargetMessageId },
            expected_revision = selection.Revision, expected_generation = selection.ExecutionGeneration
        };
        try
        {
            var result = await connection.RequestAsync("session.mutate", request, token, beforeSend: () =>
            {
                lock (state)
                {
                    CheckRewindSelection(connection, state, selection);
                    Volatile.Write(ref selection.Outstanding, true);
                    _rewinds[state.Id] = selection;
                    state.RewindMount = new object();
                }
            }, responseTimeout: TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            CheckRewindSelection(connection, state, selection);
            if (result.String("status") == "outcome_unknown") throw UnresolvedEdit();
            Volatile.Write(ref selection.Count, GatewayRewindWire.Receipt(result, selection));
            state.Advance(selection.ExecutionGeneration + 1, selection.Revision + 1);
            lock (state) state.History?.Invalidate();
            ClearPrompts(state.Id);
        }
        catch (GatewayRpcException problem) when (problem.Refusal is "invalid_params" or "revision_conflict" or
            "stale_generation" or "generation_conflict" or "session_busy" or "unknown_execution" or "permission_denied" or
            "not_found" or "session_archived" or "unsupported_operation" or "runtime_coordination_required" ||
            problem.Code == -32601 && problem.Refusal != "outcome_unknown")
        {
            ForgetRewind(state.Id);
            throw;
        }
    }
}
