using System.Text.Json;

namespace Hermes.Gateway;

public sealed partial class GatewayClient
{
    async Task ProcessEventsAsync(GatewayConnection connection)
    {
        try
        {
            await foreach (var frame in connection.EventsAsync().ConfigureAwait(false))
            {
                if (_connection != connection)
                    return;
                await _projection.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (frame.String("method") == "event")
                        await ProjectAsync(connection, GatewayJson.Event(frame.Get("params"), false, ProfileId)).ConfigureAwait(false);
                    else if (frame.TryGetProperty("id", out var id))
                        await ServerRequestAsync(connection, frame, id).ConfigureAwait(false);
                }
                finally
                {
                    _projection.Release();
                }
            }
        }
        catch (Exception failure)
        {
            if (_connection != connection)
                return;
            // Do not continue a stream with missing or malformed state.
            if (connection.IsOpen)
                connection.Abort();
            Disconnected?.Invoke(failure);
        }
    }

    void CheckRequestIds(GatewayConnection connection, string session, IReadOnlyList<GatewayPrompt> prompts)
    {
        // Approval RPCs include the session. A JSON-RPC response carries only the
        // server request ID, so two live owners on one socket are ambiguous.
        HashSet<string>? ids = null;
        foreach (var prompt in prompts)
            if (prompt.IsServerRequest) (ids ??= []).Add(prompt.Id);
        if (ids == null || !_prompts.Any(item => item.Key.SessionId != session &&
            item.Value.IsServerRequest && ids.Contains(item.Key.PromptId))) return;
        connection.Abort();
        throw new InvalidDataException("A gateway request ID was reused across conversations.");
    }

    async Task ServerRequestAsync(GatewayConnection connection, JsonElement frame, JsonElement id)
    {
        var prompt = GatewayJson.ServerPrompt(frame);
        if (prompt is null || !_sessions.ContainsKey(prompt.SessionId) || Received == null)
        {
            await connection.DeclineAsync(id).ConfigureAwait(false);
            return;
        }
        CheckRequestIds(connection, prompt.SessionId, [prompt]);
        if (_prompts.TryAdd((prompt.SessionId, prompt.Id), prompt))
            Received?.Invoke(new GatewayEvent(prompt.Kind + ".request", prompt.SessionId, prompt.Text, prompt.Payload, prompt));
    }

    async Task ProjectAsync(GatewayConnection connection, GatewayEvent item)
    {
        if (item.Type is "btw.complete" or "background.complete")
        {
            // The live reader already correlated the answer. Count only its stream position.
            if (item.SessionId is { } id && _sessions.TryGetValue(id, out var parent) &&
                item.ReplayEpoch == parent.Epoch && item.Sequence == parent.Sequence + 1) parent.Sequence++;
            return;
        }
        if (item.Type == "request.cancel" && item.Payload.String("id") is { } withdrawn)
        {
            foreach (var entry in _prompts)
            {
                if (entry.Value.IsServerRequest && entry.Key.PromptId == withdrawn &&
                    (string.IsNullOrEmpty(item.SessionId) || entry.Key.SessionId == item.SessionId))
                    _prompts.TryRemove(entry);
            }
        }
        if (string.IsNullOrEmpty(item.SessionId))
        {
            if (item.Type != "session.control.update" && !item.Type.StartsWith("subagent.", StringComparison.Ordinal) &&
                !(item.Type == "session.updated" && item.Payload.String("operation") == "rewind"))
                Received?.Invoke(item);
            return;
        }
        if (!_sessions.TryGetValue(item.SessionId, out var state))
            return;

        if (item.Type.StartsWith("subagent.", StringComparison.Ordinal) &&
            (item.Subagent == null || item.ReplayEpoch != state.Epoch || item.Sequence == null ||
             item.ExecutionGeneration is { } generation && generation != state.Generation))
        {
            if (item.ReplayEpoch == state.Epoch && item.Sequence == state.Sequence + 1) state.Sequence++;
            return;
        }

        if (item.Type == "session.updated" && item.Payload.String("operation") == "rewind")
        {
            if (ObserveRewind(state, item))
                await ReattachAsync(connection, state, CancellationToken.None).ConfigureAwait(false);
            return;
        }
        if (item is { Type: "session.control.update", Control: null })
        {
            // Count a rejected update only when it occupies the next slot in this stream.
            // A foreign card must never remount the chat or replace an open approval.
            if (item.ReplayEpoch == state.Epoch && item.Sequence == state.Sequence + 1)
                state.Sequence++;
            return;
        }
        if (item.Type == "session.replay_gap" || (item.ReplayEpoch != null && item.ReplayEpoch != state.Epoch))
        {
            await ReattachAsync(connection, state, CancellationToken.None).ConfigureAwait(false);
            return;
        }
        if (item.Sequence > state.Sequence + 1)
        {
            var recovered = await ReplayAsync(connection, state, CancellationToken.None).ConfigureAwait(false);
            if (!recovered || item.Sequence > state.Sequence + 1)
            {
                await ReattachAsync(connection, state, CancellationToken.None).ConfigureAwait(false);
                return;
            }
        }
        Dispatch(state, item);
    }

    void Dispatch(SessionState state, GatewayEvent item)
    {
        if (item.Sequence is { } sequence)
        {
            if (sequence <= state.Sequence)
                return;
            state.Sequence = sequence;
        }
        if (item.Type is "btw.complete" or "background.complete") return;
        // A child never owns the parent turn. This also applies to events restored through replay.
        if (item.Type.StartsWith("subagent.", StringComparison.Ordinal))
        {
            if (item.Subagent != null && item.Sequence != null && item.ReplayEpoch == state.Epoch &&
                (item.ExecutionGeneration == null || item.ExecutionGeneration == state.Generation))
                Received?.Invoke(item);
            return;
        }
        if (item.ExecutionGeneration < state.Generation)
            return;
        if (item.Type == "session.updated" && item.Payload.String("operation") == "resolve_unknown")
        {
            if (item.ReplayEpoch != state.Epoch || item.Sequence is not > 0 || item.Payload.String("session_id") != state.Id ||
                item.Payload.String("profile_id") is { } profile && profile != state.Owner.ProfileId ||
                item.ExecutionGeneration is not > 0 || item.Payload.Long("execution_generation") != item.ExecutionGeneration ||
                item.Payload.Long("revision") is not > 0 || item.Payload.Long("revision") < state.Revision)
                return;
            if (item.Payload.Long("interrupted_row_id") is > 0 and { } row)
                item = item with { InterruptedSequence = row };
        }
        if (item.Type == "session.control.update")
        {
            // A card update cannot start a turn or settle the user's pending approval.
            if (item.Control == null || item.Sequence == null || item.ReplayEpoch != state.Epoch) return;
            lock (state)
            {
                state.ControlVersion++;
                if (state.Control?.SameCards(item.Control) == true)
                    item = item with { Control = state.Control };
                else
                    state.Control = item.Control;
            }
            if (_connection is { } owner) owner.ControlReads = 1;
            Received?.Invoke(item);
            return;
        }
        if (item.ExecutionGeneration > state.Generation)
            ClearPrompts(state.Id);
        if (item.Type == "session.info" && item.QueueHeld is { } held && item.Sequence is { } queueSequence &&
            item.ReplayEpoch == state.Epoch)
            state.QueueState(queueSequence, held);
        var revision = item.Type is "session.info" or "session.updated" ? item.Payload.Long("revision") : null;
        state.Advance(item.ExecutionGeneration, revision);
        state.Queue.Observe(item, state.Owner);
        if (item.Type == "todo.updated")
        {
            if (item.TodoState == null || item.TodoState.Revision < state.TodoState?.Revision)
                return;
            Volatile.Write(ref state.TodoState, item.TodoState);
        }
        if (item.Prompt is { } prompt)
        {
            if (prompt.ExecutionGeneration != state.Generation || !_prompts.TryAdd((state.Id, prompt.Id), prompt))
                return;
        }
        if (item.Type is "approval.settled" or "clarify.settled" && item.Payload.String("prompt_id") is { } settled)
            _prompts.TryRemove((state.Id, settled), out _);
        if (state.History != null)
            item = state.History.Observe(item, state.Generation);
        Received?.Invoke(item);
    }

    void ClearPrompts(string sessionId)
    {
        foreach (var entry in _prompts)
        {
            if (entry.Key.SessionId == sessionId)
                _prompts.TryRemove(entry);
        }
    }

    async Task RestoreAsync(GatewayConnection connection, CancellationToken cancellationToken)
    {
        await _projection.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var state in _sessions.Values.ToArray())
            {
                try
                {
                    await ReplayAsync(connection, state, cancellationToken).ConfigureAwait(false);
                }
                catch (GatewayRpcException problem) when (problem.Message is "not_found" or "permission_denied")
                {
                    // After a restart a stored session may exist without a live event ring.
                }
                await ReattachAsync(connection, state, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _projection.Release();
        }
    }

    async Task ReattachAsync(GatewayConnection connection, SessionState state, CancellationToken cancellationToken)
    {
        try
        {
            int limit = connection.TranscriptPaging ? state.History?.Limit ?? 0 : 0;
            var result = await connection.RequestAsync("session.resume",
                new { session_id = state.Id, source = "desktop", omit_messages = state.SummaryOnly || limit > 0 ? true : (bool?)null },
                cancellationToken).ConfigureAwait(false);
            var snapshot = await InstallAsync(connection, result, cancellationToken, state.SummaryOnly ? state.Id : null,
                limit, rewindObserver: state, rewound: state.RewindBaseline != null).ConfigureAwait(false);
            if (state.Id != snapshot.Id)
            {
                _sessions.TryRemove(state.Id, out _);
                RetireSideQuestions(state: state);
                InvalidateEdits(state.Id);
            }
            Received?.Invoke(new GatewayEvent("session.snapshot", state.Id, "", snapshot.Info,
                Sequence: snapshot.LastSequence, ExecutionGeneration: snapshot.ExecutionGeneration,
                ReplayEpoch: snapshot.ReplayEpoch, Replayed: true, Snapshot: snapshot));
        }
        catch (GatewayRpcException problem) when (problem.Message is "not_found" or "permission_denied")
        {
            _sessions.TryRemove(state.Id, out _);
            RetireSideQuestions(state: state);
            InvalidateEdits(state.Id);
            ClearPrompts(state.Id);
            Received?.Invoke(new GatewayEvent("session.unavailable", state.Id, problem.Message, default));
        }
    }

    async Task<bool> ReplayAsync(GatewayConnection connection, SessionState state, CancellationToken cancellationToken)
    {
        while (true)
        {
            var before = state.Sequence;
            var result = await connection.RequestAsync("session.events.since", new
            {
                session_id = state.Id,
                last_sequence = before,
                replay_epoch = state.Epoch,
                max_bytes = connection.Ready.Flag("replay_paging") ? 256 * 1024 : (int?)null
            }, cancellationToken).ConfigureAwait(false);
            if (result.Flag("truncated") || result.Flag("snapshot_required") || result.String("replay_epoch") != state.Epoch)
                return false;
            foreach (var raw in result.Items("events"))
            {
                var item = GatewayJson.Event(raw, true, ProfileId);
                if (item.SessionId != state.Id || item.ReplayEpoch != state.Epoch || item.Sequence == null ||
                    item.Sequence > state.Sequence + 1 || item.Type == "session.replay_gap")
                    return false;
                if (item.Type == "session.updated" && item.Payload.String("operation") == "rewind")
                {
                    if (ObserveRewind(state, item)) return false;
                    continue;
                }
                Dispatch(state, item);
            }
            if (!result.Flag("more"))
                return state.Sequence >= result.Number("latest_seq");
            if (before == state.Sequence)
                return false;
        }
    }

    public Task RespondAsync(GatewayPrompt prompt, string answer, CancellationToken cancellationToken = default) =>
        AnswerAsync(prompt, answer, null, null, cancellationToken);

    /// <summary>A batched schedule approval requires the explicit set of job indices selected by the user.</summary>
    public Task RespondApprovalAsync(GatewayPrompt prompt, string choice, IReadOnlyList<int> include,
        CancellationToken cancellationToken = default) =>
        AnswerAsync(prompt, choice, include, null, cancellationToken);

    public Task RespondQuestionsAsync(GatewayPrompt prompt, IReadOnlyDictionary<string, string?> answers,
        CancellationToken cancellationToken = default) =>
        AnswerAsync(prompt, "", null, answers, cancellationToken);

    /// <summary>True only for this exact question on the current live mount. A remount replaces its identity.</summary>
    public bool IsPromptCurrent(GatewayPrompt prompt) =>
        _connection is { IsOpen: true } connection && _sessions.TryGetValue(prompt.SessionId, out var session) &&
        session.ConnectionIdentity == connection.MountIdentity && !Volatile.Read(ref session.ChangingMount) &&
        Volatile.Read(ref session.Generation) >= Volatile.Read(ref session.IncomingGeneration) &&
        (prompt.IsServerRequest || Volatile.Read(ref session.Generation) == prompt.ExecutionGeneration) &&
        _prompts.TryGetValue((prompt.SessionId, prompt.Id), out var open) && ReferenceEquals(open, prompt);

    async Task AnswerAsync(GatewayPrompt prompt, string answer, IReadOnlyList<int>? include,
        IReadOnlyDictionary<string, string?>? answers, CancellationToken cancellationToken)
    {
        var connection = Connection;
        var key = (prompt.SessionId, prompt.Id);
        const string expired = "This gateway question has expired or been answered.";
        if (!IsPromptCurrent(prompt)) throw new InvalidOperationException(expired);

        void TakePrompt()
        {
            // Validate again under the transport send lock. A lost acknowledgement
            // cannot authorize retry, and a pending remount invalidates the review.
            if (_connection != connection || !IsPromptCurrent(prompt) ||
                !_prompts.TryRemove(new KeyValuePair<(string, string), GatewayPrompt>(key, prompt)))
                throw new InvalidOperationException(expired);
        }

        var approval = prompt.Kind == "approval";
        if (approval)
        {
            if (answers != null || (answer != "deny" && (string.IsNullOrWhiteSpace(prompt.Text) ||
                !prompt.Choices.Contains(answer) || answer is not ("once" or "session" or "always"))))
                throw new ArgumentException("Choose an approval option offered by the gateway.", nameof(answer));
            var jobs = prompt.Payload.Items("jobs").Select(job => job.Number("index")).ToHashSet();
            if ((answer != "deny" && jobs.Count > 0 && include is not { Count: > 0 }) ||
                (include != null && (answer == "deny" || include.Any(index => !jobs.Contains(index)))))
                throw new ArgumentException("Select the scheduled jobs to approve.", nameof(include));
        }
        if (prompt.IsServerRequest)
        {
            object result;
            if (approval)
                result = new { choice = answer, include };
            else
            {
                var ids = prompt.Payload.Items("questions").Select(question => question.Require("qid")).ToArray();
                if (answers is null && ids.Length == 1)
                    answers = new Dictionary<string, string?> { [ids[0]] = string.IsNullOrWhiteSpace(answer) ? null : answer };
                if (answers is null || answers.Count != ids.Length || ids.Any(id => !answers.ContainsKey(id)))
                    throw new ArgumentException("Answer or skip each question in the request.", nameof(answers));
                result = new { answers };
            }
            await connection.ReplyAsync(prompt.Id, result, cancellationToken, TakePrompt).ConfigureAwait(false);
        }
        else
        {
            if (answers != null || (!approval && include != null))
                throw new ArgumentException("This prompt expects a single answer.");
            var response = await connection.RequestAsync(prompt.Kind + ".respond", new
            {
                session_id = prompt.SessionId, execution_generation = prompt.ExecutionGeneration,
                prompt_id = prompt.Id, choice = approval ? answer : null, answer = approval ? null : answer, include
            }, cancellationToken, TakePrompt).ConfigureAwait(false);
            if (response.String("prompt_id") != prompt.Id || response.String("status") is not ("resolved" or "already_resolved"))
                throw new InvalidDataException("This gateway response belongs to a different question.");
        }
    }
}
