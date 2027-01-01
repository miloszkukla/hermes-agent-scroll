using System.Collections.Frozen;
using System.Text;
using System.Text.Json;

namespace Hermes.Gateway;

public sealed partial class GatewayClient
{
    /// <summary>Null before discovery. A refusal scoped to one managed worker does not disable other chats.</summary>
    public bool? SupportsSubagents => _connection is { IsOpen: true } owner ? Capability(owner.SubagentReads) : null;

    static InvalidOperationException StaleChild() =>
        new("The selected subagent or its conversation changed. Refresh the list and select it again.");

    // The socket reader can see a parent admission or child retirement before an earlier UI
    // callback returns. Fence the pending write immediately. Never advance the parent from a child.
    void ObserveSubagentFence(JsonElement frame)
    {
        if (frame.String("session_id") is not { } id || !_sessions.TryGetValue(id, out var state) ||
            frame.Long("seq") is not { } seq || frame.String("replay_epoch") == state.Epoch && seq <= state.Sequence)
            return;
        var data = frame.Get("payload");
        if (frame.String("type") is "subagent.start" or "subagent.spawn_requested" or "subagent.complete")
        {
            if (data.String("subagent_id") == Volatile.Read(ref state.CheckingSubagent))
                Volatile.Write(ref state.CheckingSubagent, null);
            return;
        }
        var generation = frame.Long("execution_generation") ?? data.Long("execution_generation");
        if (generation > Volatile.Read(ref state.IncomingGeneration))
            Volatile.Write(ref state.IncomingGeneration, generation.Value);
    }

    void CheckSubagents(GatewayConnection connection, SessionState state, SubagentScope scope)
    {
        if (connection != _connection || !connection.IsOpen || scope.Connection != connection.MountIdentity ||
            _sessions.GetValueOrDefault(state.Id) != state || scope.Mount != state.SubagentMount ||
            scope.Generation != Volatile.Read(ref state.Generation) || scope.Generation < Volatile.Read(ref state.IncomingGeneration) ||
            state.Owner.InstanceId != InstanceId ||
            state.Owner.ProfileId != ProfileId || state.RewindBaseline != null)
            throw StaleChild();
    }

    (GatewayConnection Owner, SessionState Session, SubagentScope Scope) ChildTarget(string sessionId)
    {
        if (!SubagentWire.ValidId(sessionId)) throw new ArgumentException("Invalid gateway session ID.", nameof(sessionId));
        var connection = Connection;
        var state = Session(sessionId);
        var scope = new SubagentScope(state.ConnectionIdentity, state.SubagentMount, Volatile.Read(ref state.Generation));
        CheckSubagents(connection, state, scope);
        return (connection, state, scope);
    }

    /// <summary>Read the mounted parent's live roster and durable task summaries only. Does not read child transcripts.</summary>
    public async Task<GatewaySubagents> ListSubagentsAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (connection, state, scope) = ChildTarget(sessionId);
        return await ListChildrenAsync(connection, state, scope, cancellationToken).ConfigureAwait(false);
    }

    async Task<GatewaySubagents> ListChildrenAsync(GatewayConnection connection, SessionState state, SubagentScope scope,
        CancellationToken token)
    {
        void Check() => CheckSubagents(connection, state, scope);
        try
        {
            var result = await connection.RequestAsync("subagent.list", new { session_id = state.Id }, token, Check)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Check();
            var roster = SubagentWire.List(result, state.Id, ProfileId, scope);
            Check();
            connection.SubagentReads = 1;
            return roster;
        }
        catch (GatewayRpcException ex) when (ex.Code == -32601)
        {
            connection.SubagentReads = -1;
            throw;
        }
    }

    /// <summary>Explicit, read-only view of a live or finished child. Poll from NextCursor until a page is
    /// empty. Reset marks a replacement, including an unavailable child. The parent stays mounted.</summary>
    public async Task<GatewaySubagentTranscript> ReadSubagentTranscriptAsync(string sessionId, string subagentId,
        GatewaySubagentCursor? cursor = null, int limit = 100, CancellationToken cancellationToken = default)
    {
        if (!SubagentWire.ValidId(subagentId)) throw new ArgumentException("Invalid subagent ID.", nameof(subagentId));
        if (limit is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(limit));
        cancellationToken.ThrowIfCancellationRequested();
        var (connection, state, scope) = ChildTarget(sessionId);
        if (cursor != null && (cursor.SessionId != sessionId || cursor.SubagentId != subagentId || cursor.Scope != scope))
            throw StaleChild();
        void Check() => CheckSubagents(connection, state, scope);
        var data = await connection.RequestAsync("session.transcript",
            new { session_id = sessionId, subagent_id = subagentId, order = "oldest", cursor = cursor?.Value, limit },
            cancellationToken, Check).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        Check();
        SubagentWire.Check(data, sessionId, ProfileId, scope.Generation, subagentId);
        var rows = data.Get("rows");
        if (data.String("session_id") != sessionId || rows.ValueKind != JsonValueKind.Array ||
            rows.GetArrayLength() > limit + 64 || data.Get("next_cursor").ValueKind == JsonValueKind.Undefined ||
            data.Get("child_session_id").ValueKind == JsonValueKind.Undefined)
            throw SubagentWire.Invalid();
        bool available = SubagentWire.OptionalFlag(data, "available") ?? throw SubagentWire.Invalid();
        bool running = SubagentWire.OptionalFlag(data, "running") ?? throw SubagentWire.Invalid();
        bool reset = SubagentWire.OptionalFlag(data, "reset") ?? throw SubagentWire.Invalid();
        string? childSession = SubagentWire.OptionalId(data, "child_session_id");
        string? next = TranscriptCursor(data.Get("next_cursor"));
        if (!available)
        {
            if (!reset || rows.GetArrayLength() != 0 || childSession != null || next != null) throw SubagentWire.Invalid();
            return new(sessionId, subagentId, null, false, running, [], FrozenSet<long>.Empty, null, true);
        }
        if (childSession == null || next == null || !reset && (cursor == null || cursor.ChildSessionId != childSession ||
            next == cursor.Value && rows.GetArrayLength() != 0)) throw SubagentWire.Invalid();
        var previews = new HashSet<long>();
        var messages = TranscriptRows(rows, previews);
        Check();
        return new(sessionId, subagentId, childSession, true, running, messages, previews.ToFrozenSet(),
            new GatewaySubagentCursor(scope, next, sessionId, subagentId, childSession), reset);
    }

    /// <summary>Read at most the selected live child's last 16 KiB. Does not fall back to another child or a local path.</summary>
    public async Task<GatewaySubagentTail> ReadSubagentTailAsync(GatewaySubagent child, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(child);
        cancellationToken.ThrowIfCancellationRequested();
        var (connection, state, scope) = ChildTarget(child.SessionId);
        if (scope != child.Scope) throw StaleChild();
        void Check() => CheckSubagents(connection, state, scope);
        var data = await connection.RequestAsync("subagent.tail",
            new { session_id = child.SessionId, subagent_id = child.SubagentId }, cancellationToken, Check).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        Check();
        SubagentWire.Check(data, state.Id, ProfileId, scope.Generation, child.SubagentId);
        return SubagentWire.Tail(data, child.SubagentId);
    }

    /// <summary>Request steering once. No reconnect, timeout or lost receipt ever resubmits the text.</summary>
    public async Task<GatewaySubagentSteer> SteerSubagentAsync(GatewaySubagent child, string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (string.IsNullOrWhiteSpace(text) || !GatewayControlWire.ValidText(text, 4000) ||
            new UTF8Encoding(false, true).GetByteCount(text) > 8192)
            throw new ArgumentException("Supply steering text of at most 4,000 characters and 8,192 UTF-8 bytes.", nameof(text));
        if (!child.CanSteer) throw StaleChild();
        var data = await ChildActionAsync(child, text, cancellationToken).ConfigureAwait(false);
        if (data.String("text") != text || data.String("status") is not ("queued" or "rejected"))
            throw SubagentWire.Invalid();
        return new(child.SubagentId, data.String("status") == "queued");
    }

    public async Task<GatewaySubagentInterrupt> InterruptSubagentAsync(GatewaySubagent child,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (!child.CanInterrupt) throw StaleChild();
        var data = await ChildActionAsync(child, null, cancellationToken).ConfigureAwait(false);
        return new(child.SubagentId, SubagentWire.OptionalFlag(data, "found") ?? throw SubagentWire.Invalid());
    }

    async Task<JsonElement> ChildActionAsync(GatewaySubagent child, string? text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (connection, state, scope) = ChildTarget(child.SessionId);
        if (scope != child.Scope) throw StaleChild();
        void CheckBeforeSend()
        {
            CheckSubagents(connection, state, scope);
            if (Volatile.Read(ref state.CheckingSubagent) != child.SubagentId) throw StaleChild();
        }
        await state.SubagentAccess.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Volatile.Write(ref state.CheckingSubagent, child.SubagentId);
            var list = await ListChildrenAsync(connection, state, scope, token).ConfigureAwait(false);
            var current = list.Subagents.FirstOrDefault(child.SameChild);
            if (current == null || !(text == null ? current.CanInterrupt : current.CanSteer)) throw StaleChild();
            // The main Python authority accepts exactly session_id, subagent_id and (for steering)
            // text. Only an advertised native owner accepts a generation and steering receipt ID.
            var result = await connection.RequestAsync(text == null ? "subagent.interrupt" : "subagent.steer", new
            {
                session_id = state.Id,
                subagent_id = child.SubagentId,
                text,
                execution_generation = connection.NativeSubagents ? scope.Generation : (long?)null,
                request_id = connection.NativeSubagents && text != null ? Guid.NewGuid().ToString("N") : null
            }, token, CheckBeforeSend).ConfigureAwait(false);
            CheckSubagents(connection, state, scope);
            SubagentWire.Check(result, state.Id, ProfileId, scope.Generation, child.SubagentId);
            return result;
        }
        finally
        {
            Volatile.Write(ref state.CheckingSubagent, null);
            state.SubagentAccess.Release();
        }
    }
}
