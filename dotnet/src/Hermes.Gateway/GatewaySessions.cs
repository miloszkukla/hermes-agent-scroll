using System.Collections.Frozen;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Gateway;

public sealed partial class GatewayClient
{
    sealed record PendingEdit(string RequestId, long Revision, long? Generation, string Operation, string Payload,
        GatewayRewindOwner Owner, string? Subscription)
    {
        internal int InFlight;
    }

    /// <summary>Live canonical sessions and stored/closed sessions are disjoint feeds in Hermes.</summary>
    public async Task<IReadOnlyList<GatewaySession>> ListAsync(string? query = null, CancellationToken cancellationToken = default)
    {
        var sessions = new List<GatewaySession>();
        GatewaySessionCursor? cursor = null;
        do
        {
            var page = await BrowseAsync(query, 200, cursor, cancellationToken).ConfigureAwait(false);
            sessions.AddRange(page.Sessions);
            cursor = page.NextCursor;
        }
        while (cursor != null);
        return sessions.OrderByDescending(row => row.IsPinned).ThenByDescending(row => row.LastActiveAt).ToArray();
    }

    public Task<GatewaySnapshot> CreateAsync(string? cwd = null, string? model = null, string? requestId = null,
        CancellationToken cancellationToken = default, string source = "gui") =>
        MountAsync("session.create", new
        {
            source = CreationSource(source),
            request_id = requestId ?? Guid.NewGuid().ToString("N"),
            cwd,
            model,
            client = _sessionIdentity ? Identity : null
        }, cancellationToken);

    public Task<GatewaySnapshot> ResumeAsync(string sessionId, CancellationToken cancellationToken = default) =>
        MountAsync("session.resume", new { session_id = sessionId, source = "desktop" }, cancellationToken, requestedId: sessionId);

    /// <summary>Subscribe to a session without loading its transcript or answering open requests.
    /// The returned Messages list is empty even for a nonempty conversation.</summary>
    public Task<GatewaySnapshot> ResumeSummaryAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (sessionId.Length > 256 || sessionId.Any(char.IsControl))
            throw new ArgumentException("Invalid gateway session ID.", nameof(sessionId));
        return MountAsync("session.resume", new { session_id = sessionId, source = "desktop", omit_messages = true },
            cancellationToken, summaryId: sessionId);
    }

    // Events can precede a snapshot on the wire. Hold projection until the snapshot installs its
    // baseline, then release only events beyond the advertised sequence number.
    async Task<GatewaySnapshot> MountAsync(string method, object parameters, CancellationToken cancellationToken,
        string? summaryId = null, int pageLimit = 0, Action<GatewaySnapshot>? beforeEvents = null, string? requestedId = null,
        GatewayConnection? requiredConnection = null, Func<JsonElement, bool?>? verify = null)
    {
        var connection = requiredConnection ?? Connection;
        await _projection.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await connection.RequestAsync(method, parameters, cancellationToken, () =>
            {
                CheckSelectionOwner(connection);
                // The target of a title/latest request is unknown until the owner replies.
                if (verify != null) Volatile.Write(ref _selecting, true);
            }).ConfigureAwait(false);
            CheckSelectionOwner(connection);
            if (verify != null) CheckSelectionIdentity(connection, result);
            var namedCreated = verify?.Invoke(result);
            if ((requestedId ?? summaryId) is { } sourceId && result.String("session_id") != sourceId)
                InvalidateEdits(sourceId);
            var snapshot = await InstallAsync(connection, result, cancellationToken, summaryId, pageLimit,
                verifySelection: verify != null).ConfigureAwait(false);
            if (namedCreated != null) snapshot = snapshot with { NamedCreated = namedCreated };
            if (requestedId != null && snapshot.Id != requestedId)
            {
                if (_sessions.TryRemove(requestedId, out var old)) RetireSideQuestions(state: old);
                ClearPrompts(requestedId);
                InvalidateEdits(requestedId);
            }
            Volatile.Write(ref _selecting, false);
            beforeEvents?.Invoke(snapshot);
            return snapshot;
        }
        finally
        {
            Volatile.Write(ref _selecting, false);
            _projection.Release();
        }
    }

    async Task<GatewaySnapshot> InstallAsync(GatewayConnection connection, JsonElement result, CancellationToken cancellationToken,
        string? summaryId = null, int pageLimit = 0, bool retryReset = true, SessionState? rewindObserver = null, bool rewound = false,
        bool verifySelection = false)
    {
        if (connection != _connection)
            throw new IOException("Gateway changed while opening a chat.");
        if (rewindObserver?.RewindBaseline is { } cut)
            ValidateRewindSnapshot(rewindObserver.Owner, result, cut.Revision, cut.Generation, cut.Epoch, cut.Sequence);
        if (summaryId != null && result.String("session_id") != summaryId)
            throw new InvalidDataException("The gateway returned a different session.");
        if (result.Get("info").String("profile_id") is { } owner && owner != ProfileId)
        {
            if (result.String("session_id") is { } foreign) InvalidateEdits(foreign);
            throw new InvalidDataException("The session belongs to a different gateway profile.");
        }
        GatewayTranscriptPage? page = null;
        var id = result.Require("session_id");
        var anchor = pageLimit > 0 ? TranscriptCursor(result.Get("transcript_cursor")) : null;
        if (pageLimit > 0 && result.Flag("messages_omitted"))
        {
            try
            {
                // The resume count describes storage, not display rows. Even a compacted chat
                // with a tiny current segment can have many earlier display pages.
                page = await LatestAsync(connection, id, pageLimit, anchor, cancellationToken).ConfigureAwait(false);
            }
            catch (GatewayRpcException problem) when (problem.Code == -32601)
            {
                connection.TranscriptPaging = false;
            }
            if (page == null || page.Reset)
            {
                if (!retryReset) throw StaleTranscript();
                var refreshed = await connection.RequestAsync("session.resume", new
                {
                    session_id = id, source = "desktop", omit_messages = page != null ? true : (bool?)null
                }, cancellationToken).ConfigureAwait(false);
                if (verifySelection)
                {
                    CheckSelectionIdentity(connection, refreshed);
                    if (refreshed.String("session_id") != id || RewindOwner(refreshed) != RewindOwner(result) ||
                        refreshed.Get("info").String("title") != result.Get("info").String("title"))
                        throw StaleSelection();
                }
                return await InstallAsync(connection, refreshed, cancellationToken, pageLimit: page == null ? 0 : pageLimit,
                    retryReset: false, rewindObserver: rewindObserver, rewound: rewound).ConfigureAwait(false);
            }
        }
        var submissionIds = new Dictionary<long, string>();
        var previews = new HashSet<long>();
        var interrupted = new HashSet<long>();
        IReadOnlyList<ChatMessage>? messages = summaryId != null ? [] : page != null ? page.Messages : result.Flag("messages_omitted")
            ? await HistoryAsync(connection, id, result.Number("message_count"), submissionIds, previews, interrupted, cancellationToken)
                .ConfigureAwait(false)
            : null;
        var snapshot = GatewayJson.Snapshot(result, messages, submissionIds, interrupted);
        CheckRequestIds(connection, snapshot.Id, snapshot.Prompts);
        // A replayed update can precede a resume whose stored plan is still catching up.
        // A replacement owner with a different epoch establishes its own baseline.
        _sessions.TryGetValue(snapshot.Id, out var previous);
        if (rewound) snapshot = snapshot with { Rewound = true };
        else if (previous != null && previous.Epoch == snapshot.ReplayEpoch &&
            previous.TodoState is { } plan && (snapshot.TodoState == null || snapshot.TodoState.Revision < plan.Revision))
            snapshot = snapshot with { TodoState = plan };
        TranscriptWindow? history = null;
        if (page != null)
        {
            var partial = result.String("partial_assistant");
            if (partial == null && result.Items("messages").LastOrDefault(row =>
                    row.Flag("streaming") && row.String("role") == "assistant" && GatewayJson.Visible(row))
                is { ValueKind: JsonValueKind.Object } streaming)
                partial = GatewayJson.Message(streaming).Content;
            if (partial == null && previous?.Epoch == snapshot.ReplayEpoch)
                partial = previous.History?.Partial(snapshot.ExecutionGeneration);
            snapshot = snapshot with
            {
                SubmissionIds = page.SubmissionIds, OlderCursor = page.OlderCursor, PreviewSequences = page.PreviewSequences,
                InterruptedSequences = page.InterruptedSequences,
                PartialAssistant = snapshot.IsRunning ? partial : null
            };
            history = new TranscriptWindow(pageLimit, anchor, page, snapshot);
        }
        else if (summaryId == null && result.Flag("messages_omitted"))
            snapshot = snapshot with
            {
                PartialAssistant = snapshot.IsRunning ? result.String("partial_assistant") : null,
                PreviewSequences = previews.ToFrozenSet()
            };
        var identity = RewindOwner(result);
        if (previous != null && previous.Owner != identity) InvalidateEdits(snapshot.Id);
        var mounted = new SessionState(snapshot, summaryId != null, history, identity, connection.MountIdentity);
        mounted.Queue.Initialize(result, identity);
        _sessions[snapshot.Id] = mounted;
        if (previous != null) RetireSideQuestions(state: previous);
        ClearPrompts(snapshot.Id);
        foreach (var prompt in snapshot.Prompts)
            _prompts[(prompt.SessionId, prompt.Id)] = prompt;
        if (summaryId != null)
            return snapshot;
        foreach (var request in result.Items("open_requests"))
        {
            if (GatewayJson.ServerPrompt(request) is null && request.String("id") != null)
                await connection.DeclineAsync(request.Get("id")).ConfigureAwait(false);
        }
        return snapshot;
    }

    static async Task<IReadOnlyList<ChatMessage>> HistoryAsync(GatewayConnection connection, string sessionId,
        long count, Dictionary<long, string> submissionIds, HashSet<long> previews, HashSet<long> interrupted,
        CancellationToken cancellationToken)
    {
        // The socket may already have events for subsequent rows. Page only through the
        // advertised baseline so those events will not add the same turn a second time.
        var messages = new List<ChatMessage>();
        var cursors = new HashSet<string>();
        string? cursor = null;
        while (count > 0)
        {
            var result = await connection.RequestAsync("session.transcript",
                new { session_id = sessionId, order = "oldest", cursor, limit = Math.Min(500, count) },
                cancellationToken).ConfigureAwait(false);
            if (result.String("session_id") != sessionId || (cursor != null && result.Flag("reset")))
                throw new InvalidDataException("The gateway transcript changed while loading. Resume the chat again.");
            var rows = result.Items("rows").ToArray();
            if (rows.Length == 0)
                throw new InvalidDataException("The gateway returned an incomplete transcript.");
            foreach (var row in rows)
            {
                if (GatewayJson.Visible(row))
                {
                    GatewayJson.ReadSubmission(row, submissionIds, interrupted);
                    messages.Add(TranscriptMessage(row, previews));
                }
                if (--count == 0) break;
            }
            cursor = result.String("next_cursor");
            if (count > 0 && (cursor == null || !cursors.Add(cursor)))
                throw new InvalidDataException("Invalid gateway transcript cursor.");
        }
        return messages;
    }

    public async Task DetachAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var state = Session(sessionId);
        var result = await RequestAsync("session.detach", new { session_id = sessionId, subscription_id = state.Subscription },
            cancellationToken).ConfigureAwait(false);
        if (result.Flag("detached") && result.String("subscription_id") == state.Subscription &&
            _sessions.TryRemove(new KeyValuePair<string, SessionState>(sessionId, state)))
        {
            RetireSideQuestions(state: state);
            ClearPrompts(sessionId);
            InvalidateEdits(sessionId);
        }
    }

    public Task<GatewayReceipt> SubmitAsync(string sessionId, string text, string? submissionId = null,
        CancellationToken cancellationToken = default) =>
        SubmitCoreAsync(sessionId, text, submissionId, null, cancellationToken);

    /// <summary>Admit a new turn and interrupt only the named turn if it is still running.</summary>
    public Task<GatewayReceipt> SubmitInterruptingAsync(GatewayReceipt target, string text, string? submissionId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target.AdmissionId);
        return SubmitCoreAsync(target.SessionId, text, submissionId, null, cancellationToken, interrupt: target.AdmissionId);
    }

    public async Task<GatewayReceipt> SubmitImagesAsync(string sessionId, string text, IReadOnlyList<ChatAttachment> images,
        string? submissionId = null, CancellationToken cancellationToken = default)
    {
        var connection = Connection;
        var state = Session(sessionId);
        if (images.Count == 0 || images.Any(image => !image.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Only image attachments are supported by this method.", nameof(images));
        var attachments = new List<object>();
        foreach (var image in images)
        {
            var staged = await connection.RequestAsync("image.attach_bytes",
                new { session_id = sessionId, filename = Path.GetFileName(image.Name), content_base64 = image.DataBase64 },
                cancellationToken, () => BeforeSessionWrite(connection, state)).ConfigureAwait(false);
            attachments.Add(new { path = staged.Require("path"), mime = staged.Require("mime") });
        }
        if (connection != _connection || _sessions.GetValueOrDefault(sessionId) != state)
            throw new IOException("Gateway changed while attaching images. Nothing was submitted.");
        return await SubmitCoreAsync(sessionId, text, submissionId, attachments, cancellationToken).ConfigureAwait(false);
    }

    async Task<GatewayReceipt> SubmitCoreAsync(string sessionId, string text, string? submissionId,
        IReadOnlyList<object>? attachments, CancellationToken cancellationToken, string? replacement = null, string? interrupt = null)
    {
        var connection = Connection;
        var state = Session(sessionId);
        if (attachments is null)
            ArgumentException.ThrowIfNullOrWhiteSpace(text);
        submissionId ??= Guid.NewGuid().ToString("N");
        ArgumentException.ThrowIfNullOrWhiteSpace(submissionId);
        JsonElement result;
        try
        {
            result = await connection.RequestAsync(replacement == null ? "prompt.submit" : "prompt.replace_queued", new
            {
                session_id = sessionId, text, submission_id = submissionId, admission_id = replacement,
                interrupt_admission_id = interrupt,
                surface = connection.Ready.Flag("reply_surface") ? "desktop" : null, attachments
            }, cancellationToken, () => BeforeSessionWrite(connection, state)).ConfigureAwait(false);
        }
        catch (Exception problem) when (problem is IOException or TimeoutException)
        {
            throw new GatewaySubmissionException(sessionId, submissionId, problem);
        }
        var receipt = ReadReceipt(result, sessionId, submissionId);
        if (receipt.AdmissionId == replacement)
            throw new InvalidDataException("A replacement must have its own admission. Resume the chat before sending again.");
        state.Advance(receipt.ExecutionGeneration, null);
        return receipt;
    }

    GatewayReceipt ReadReceipt(JsonElement result, string sessionId, string submissionId, string? admissionId = null)
    {
        var destination = result.Get("ref");
        var id = result.Require("admission_id");
        if (destination.String("session_id") != sessionId || destination.String("profile_id") != ProfileId ||
            (admissionId != null && admissionId != id))
            throw new InvalidDataException("Gateway receipt did not match the request. Resume before sending again.");
        return new GatewayReceipt(sessionId, submissionId, id, result.Require("status"), result.String("outcome"),
            result.Long("execution_generation")) { SteerEvidence = result.String("steer_evidence") };
    }

    public async Task<GatewayReceipt> ReceiptAsync(GatewayReceipt receipt, CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync("prompt.receipt",
            new { session_id = receipt.SessionId, admission_id = receipt.AdmissionId }, cancellationToken).ConfigureAwait(false);
        return ReadReceipt(result, receipt.SessionId, receipt.SubmissionId, receipt.AdmissionId);
    }

    public Task<GatewayReceipt> CancelAsync(GatewayReceipt receipt, CancellationToken cancellationToken = default) =>
        QueueControlAsync("prompt.cancel", receipt, cancellationToken);

    public Task<GatewayReceipt> SteerQueuedAsync(GatewayReceipt receipt, CancellationToken cancellationToken = default) =>
        QueueControlAsync("prompt.steer_queued", receipt, cancellationToken);

    public Task<GatewayReceipt> SendQueuedNextAsync(GatewayReceipt receipt, CancellationToken cancellationToken = default) =>
        QueueControlAsync("prompt.send_queued_next", receipt, cancellationToken);

    public Task<GatewayReceipt> ReplaceQueuedAsync(GatewayReceipt receipt, string text, string? submissionId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(receipt.AdmissionId);
        return SubmitCoreAsync(receipt.SessionId, text, submissionId, null, cancellationToken, receipt.AdmissionId);
    }

    async Task<GatewayReceipt> QueueControlAsync(string method, GatewayReceipt receipt, CancellationToken cancellationToken)
    {
        var connection = Connection;
        var cancel = connection.NativeQueue && method == "prompt.cancel";
        if (cancel && receipt.Status == "started" && receipt.ExecutionGeneration is not >= 0)
            throw StaleQueue();
        var result = await connection.RequestAsync(method, new
        {
            session_id = receipt.SessionId, admission_id = receipt.AdmissionId,
            queued_only = cancel && receipt.Status == "queued" ? true : (bool?)null,
            execution_generation = cancel && receipt.Status == "started" ? receipt.ExecutionGeneration : null
        }, cancellationToken).ConfigureAwait(false);
        var updated = ReadReceipt(result, receipt.SessionId, receipt.SubmissionId, receipt.AdmissionId);
        if (_sessions.TryGetValue(receipt.SessionId, out var state)) state.Advance(updated.ExecutionGeneration, null);
        return updated;
    }

    public async Task<JsonElement> ResumeQueueAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var state = Session(sessionId);
        var handle = await RequestAsync("prompt.resume_queue", new { session_id = sessionId }, cancellationToken).ConfigureAwait(false);
        if (handle.Get("ref").String("session_id") != sessionId || handle.Get("ref").String("profile_id") != ProfileId)
            throw new InvalidDataException("The queue handle belongs to a different gateway session.");
        state.Advance(handle.Long("execution_generation"), handle.Long("revision"));
        return handle;
    }

    public Task<JsonElement> InterruptAsync(string sessionId, CancellationToken cancellationToken = default) =>
        RequestAsync("session.interrupt", new { session_id = sessionId, execution_generation = Session(sessionId).Generation },
            cancellationToken);

    public Task<JsonElement> InterruptAsync(string sessionId, bool holdQueue, CancellationToken cancellationToken = default) =>
        RequestAsync("session.interrupt", new
        {
            session_id = sessionId, execution_generation = Session(sessionId).Generation, hold_queue = holdQueue
        }, cancellationToken);

    public async Task<JsonElement> SteerAsync(string sessionId, string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var generation = Session(sessionId).Generation;
        var response = await RequestAsync("session.steer", new { session_id = sessionId, execution_generation = generation, text },
            cancellationToken).ConfigureAwait(false);
        return CheckedSteer(response, text, generation);
    }

    static JsonElement CheckedSteer(JsonElement response, string text, long generation)
    {
        if (response.Flag("voice_stopped")) return response;
        if (response.String("status") is not ("queued" or "rejected") || response.String("text") != text ||
            response.Long("execution_generation") != generation || response.Flag("delivered"))
            throw new InvalidDataException("The correction acknowledgement did not match this turn. Check the conversation before sending again.");
        return response;
    }

    public Task<JsonElement> SlashAsync(string sessionId, string command, CancellationToken cancellationToken = default) =>
        RequestAsync("slash.exec", new { session_id = sessionId, command }, cancellationToken);

    public Task<JsonElement> RenameAsync(string sessionId, string title, CancellationToken cancellationToken = default) =>
        MutateAsync(sessionId, "rename", new { title = SessionTitles.Validate(title) }, cancellationToken: cancellationToken);

    public Task<JsonElement> ArchiveAsync(string sessionId, bool archived, CancellationToken cancellationToken = default) =>
        MutateAsync(sessionId, "archive", new { archived }, cancellationToken: cancellationToken);

    public Task<string> BranchAsync(string sessionId, string? title = null, long? throughMessageId = null,
        CancellationToken cancellationToken = default) =>
        BranchCoreAsync(sessionId, title, throughMessageId, null, cancellationToken);

    async Task<string> BranchCoreAsync(string sessionId, string? title, long? throughMessageId, GatewayBranch? reviewed,
        CancellationToken cancellationToken)
    {
        if (throughMessageId is <= 0)
            throw new ArgumentOutOfRangeException(nameof(throughMessageId));
        var payload = new Dictionary<string, object>();
        if (title != null)
            payload["title"] = SessionTitles.Validate(title);
        if (throughMessageId != null)
            payload["through_message_id"] = throughMessageId.Value;
        var response = await MutateCoreAsync(sessionId, "branch", payload, null, reviewed, cancellationToken).ConfigureAwait(false);
        return response.Require("branched_session_id");
    }

    public Task<JsonElement> MutateAsync(string sessionId, string operation, object payload,
        string? requestId = null, CancellationToken cancellationToken = default) =>
        MutateCoreAsync(sessionId, operation, payload, requestId, null, cancellationToken);

    async Task<JsonElement> MutateCoreAsync(string sessionId, string operation, object payload,
        string? requestId, GatewaySessionEdit? reviewed, CancellationToken cancellationToken)
    {
        if (operation == "rewind")
            throw new InvalidOperationException("Prepare and confirm a saved prompt with PrepareRewindAsync and RewindAsync.");
        cancellationToken.ThrowIfCancellationRequested();
        var connection = Connection;
        var state = Session(sessionId);
        var json = JsonSerializer.SerializeToElement(payload);
        var encoded = json.GetRawText();
        PendingEdit edit, fresh;
        lock (state)
        {
            CheckSessionEdit(connection, state, reviewed);
            var generation = operation is "rename" or "archive" or "sidebar" ? null : (long?)state.Generation;
            fresh = new PendingEdit(requestId ?? Guid.NewGuid().ToString("N"), state.Revision, generation, operation, encoded,
                state.Owner, reviewed != null && connection.NativeSelection ? state.Subscription : null);
            // A lost ACK must retry the exact edit at the original fences, even after reattachment.
            edit = _edits.GetOrAdd(sessionId, fresh);
            if (edit.Operation != operation || edit.Payload != encoded || edit.Owner != state.Owner ||
                requestId != null && requestId != edit.RequestId || Interlocked.Exchange(ref edit.InFlight, 1) != 0)
                throw UnresolvedEdit();
        }
        bool sent = false;
        void Send()
        {
            lock (state)
            {
                CheckSessionEdit(connection, state, reviewed);
                if (!ReferenceEquals(_edits.GetValueOrDefault(sessionId), edit)) throw StaleSelection();
                BeforeSessionWrite(connection, state);
                sent = true;
            }
        }
        try
        {
            var result = await connection.RequestAsync("session.mutate", new
            {
                session_id = sessionId, request_id = edit.RequestId, operation, payload = json,
                expected_revision = edit.Revision, expected_generation = edit.Generation, expected_subscription_id = edit.Subscription
            }, cancellationToken, Send).ConfigureAwait(false);
            if (result.String("status") == "outcome_unknown") throw UnresolvedEdit();
            if (connection != _connection || _sessions.GetValueOrDefault(sessionId) != state ||
                result.String("session_id") != sessionId || result.String("operation") != operation ||
                !MatchesSideOwner(result, state) ||
                operation is "branch" or "rename" && result.Long("revision") != edit.Revision + 1 ||
                operation == "branch" && (!SubagentWire.ValidId(result.String("branched_session_id")) ||
                    result.String("branched_session_id") == sessionId || result.String("branched_session_id") == state.Owner.StoredId ||
                    result.TryGetProperty("execution_generation", out _) && result.Long("execution_generation") != edit.Generation) ||
                operation == "rename" && result.String("title") != json.String("title"))
                throw new InvalidDataException("Gateway mutation receipt does not match the request.");
            state.Advance(null, result.Long("revision"));
            _edits.TryRemove(new KeyValuePair<string, PendingEdit>(sessionId, edit));
            return result;
        }
        catch (GatewayRpcException error) when (error.Refusal != "outcome_unknown")
        {
            _edits.TryRemove(new KeyValuePair<string, PendingEdit>(sessionId, edit));
            throw;
        }
        finally
        {
            if (!sent && ReferenceEquals(edit, fresh))
                _edits.TryRemove(new KeyValuePair<string, PendingEdit>(sessionId, edit));
            Volatile.Write(ref edit.InFlight, 0);
        }
    }
}
