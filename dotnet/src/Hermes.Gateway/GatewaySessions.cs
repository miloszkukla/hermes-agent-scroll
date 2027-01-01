using System.Text.Json;
using Hermes.Core;

namespace Hermes.Gateway;

public sealed partial class GatewayClient
{
    sealed record PendingEdit(string RequestId, long Revision, long? Generation, string Operation, string Payload);

    /// <summary>Live canonical sessions and stored/closed sessions are disjoint feeds in Hermes.</summary>
    public async Task<IReadOnlyList<GatewaySession>> ListAsync(string? query = null, CancellationToken cancellationToken = default)
    {
        query = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        if (query?.Length > 200)
            throw new ArgumentOutOfRangeException(nameof(query), "Session search is limited to 200 characters.");
        var client = Connection;
        var live = await client.RequestAsync("session.list",
            new { scope = "live", limit = 200, picker = _picker ? true : (bool?)null }, cancellationToken).ConfigureAwait(false);
        var sessions = new Dictionary<string, GatewaySession>();
        foreach (var item in live.Items("sessions").Select(GatewayJson.Session))
        {
            if (query is null || item.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
                sessions.TryAdd(item.Id, item);
        }
        string? cursor = null;
        var cursors = new HashSet<string>();
        do
        {
            var stored = await client.RequestAsync("session.list",
                new { scope = "stored", limit = 200, picker = _picker ? true : (bool?)null, query, cursor },
                cancellationToken).ConfigureAwait(false);
            foreach (var item in stored.Items("sessions").Select(GatewayJson.Session))
                sessions.TryAdd(item.Id, item);
            cursor = stored.String("next_cursor");
            if (cursor != null && !cursors.Add(cursor))
                throw new InvalidDataException("Repeated gateway session list cursor.");
        }
        while (cursor != null);
        return sessions.Values.OrderByDescending(row => row.IsPinned).ThenByDescending(row => row.LastActiveAt).ToArray();
    }

    public Task<GatewaySnapshot> CreateAsync(string? cwd = null, string? model = null, string? requestId = null,
        CancellationToken cancellationToken = default) =>
        MountAsync("session.create", new
        {
            source = "gui",
            request_id = requestId ?? Guid.NewGuid().ToString("N"),
            cwd,
            model,
            client = _sessionIdentity ? Identity : null
        }, cancellationToken);

    public Task<GatewaySnapshot> ResumeAsync(string sessionId, CancellationToken cancellationToken = default) =>
        MountAsync("session.resume", new { session_id = sessionId, source = "desktop" }, cancellationToken);

    // Events can precede a snapshot on the wire. Hold projection until the snapshot installs its
    // baseline, then release only events beyond the advertised sequence number.
    async Task<GatewaySnapshot> MountAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        var connection = Connection;
        await _projection.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await connection.RequestAsync(method, parameters, cancellationToken).ConfigureAwait(false);
            return await InstallAsync(connection, result, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _projection.Release();
        }
    }

    async Task<GatewaySnapshot> InstallAsync(GatewayConnection connection, JsonElement result, CancellationToken cancellationToken)
    {
        if (connection != _connection)
            throw new IOException("Gateway changed while opening a chat.");
        if (result.Get("info").String("profile_id") is { } owner && owner != ProfileId)
            throw new InvalidDataException("The session belongs to a different gateway profile.");
        var submissionIds = new Dictionary<long, string>();
        var messages = result.Flag("messages_omitted")
            ? await HistoryAsync(connection, result.Require("session_id"), result.Number("message_count"), submissionIds, cancellationToken)
                .ConfigureAwait(false)
            : null;
        var snapshot = GatewayJson.Snapshot(result, messages, submissionIds);
        _sessions[snapshot.Id] = new SessionState(snapshot);
        ClearPrompts(snapshot.Id);
        foreach (var prompt in snapshot.Prompts)
            _prompts[(prompt.SessionId, prompt.Id)] = prompt;
        foreach (var request in result.Items("open_requests"))
        {
            if (GatewayJson.ServerPrompt(request) is null && request.String("id") != null)
                await connection.DeclineAsync(request.Get("id")).ConfigureAwait(false);
        }
        return snapshot;
    }

    static async Task<IReadOnlyList<ChatMessage>> HistoryAsync(GatewayConnection connection, string sessionId,
        long count, Dictionary<long, string> submissionIds, CancellationToken cancellationToken)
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
                    GatewayJson.ReadSubmissionId(row, submissionIds);
                    messages.Add(GatewayJson.Message(row));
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
            ClearPrompts(sessionId);
            _edits.TryRemove(sessionId, out _);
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
        Session(sessionId);
        if (images.Count == 0 || images.Any(image => !image.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Only image attachments are supported by this method.", nameof(images));
        var attachments = new List<object>();
        foreach (var image in images)
        {
            var staged = await connection.RequestAsync("image.attach_bytes",
                new { session_id = sessionId, filename = Path.GetFileName(image.Name), content_base64 = image.DataBase64 },
                cancellationToken).ConfigureAwait(false);
            attachments.Add(new { path = staged.Require("path"), mime = staged.Require("mime") });
        }
        if (connection != _connection)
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
            }, cancellationToken).ConfigureAwait(false);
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
        var result = await RequestAsync(method,
            new { session_id = receipt.SessionId, admission_id = receipt.AdmissionId }, cancellationToken).ConfigureAwait(false);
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
        if (response.Flag("voice_stopped")) return response;
        if (response.String("status") is not ("queued" or "rejected") || response.String("text") != text ||
            response.Long("execution_generation") != generation || response.Flag("delivered"))
            throw new InvalidDataException("The correction acknowledgement did not match this turn. Check the conversation before sending again.");
        return response;
    }

    public Task<JsonElement> SlashAsync(string sessionId, string command, CancellationToken cancellationToken = default) =>
        RequestAsync("slash.exec", new { session_id = sessionId, command }, cancellationToken);

    public Task<JsonElement> RenameAsync(string sessionId, string title, CancellationToken cancellationToken = default) =>
        MutateAsync(sessionId, "rename", new { title }, cancellationToken: cancellationToken);

    public Task<JsonElement> ArchiveAsync(string sessionId, bool archived, CancellationToken cancellationToken = default) =>
        MutateAsync(sessionId, "archive", new { archived }, cancellationToken: cancellationToken);

    public async Task<string> BranchAsync(string sessionId, string? title = null, long? throughMessageId = null,
        CancellationToken cancellationToken = default)
    {
        if (throughMessageId is <= 0)
            throw new ArgumentOutOfRangeException(nameof(throughMessageId));
        var payload = new Dictionary<string, object>();
        if (title != null)
            payload["title"] = title;
        if (throughMessageId != null)
            payload["through_message_id"] = throughMessageId.Value;
        var response = await MutateAsync(sessionId, "branch", payload, cancellationToken: cancellationToken).ConfigureAwait(false);
        return response.Require("branched_session_id");
    }

    public async Task<JsonElement> MutateAsync(string sessionId, string operation, object payload,
        string? requestId = null, CancellationToken cancellationToken = default)
    {
        var connection = Connection;
        var state = Session(sessionId);
        var json = JsonSerializer.SerializeToElement(payload);
        var encoded = json.GetRawText();
        PendingEdit edit;
        lock (state)
        {
            var generation = operation is "rename" or "archive" or "sidebar" ? null : (long?)state.Generation;
            var fresh = new PendingEdit(requestId ?? Guid.NewGuid().ToString("N"), state.Revision, generation, operation, encoded);
            // A lost ACK must retry the exact edit at the original fences, even after reattachment.
            edit = _edits.AddOrUpdate(sessionId, fresh, (_, old) => old.Operation == operation &&
                old.Payload == encoded && (requestId == null || requestId == old.RequestId) ? old : fresh);
        }
        try
        {
            var result = await connection.RequestAsync("session.mutate", new
            {
                session_id = sessionId, request_id = edit.RequestId, operation, payload = json,
                expected_revision = edit.Revision, expected_generation = edit.Generation
            }, cancellationToken).ConfigureAwait(false);
            if (result.String("session_id") != sessionId || result.String("operation") != operation)
                throw new InvalidDataException("Gateway mutation receipt does not match the request.");
            state.Advance(null, result.Long("revision"));
            _edits.TryRemove(new KeyValuePair<string, PendingEdit>(sessionId, edit));
            return result;
        }
        catch (GatewayRpcException)
        {
            _edits.TryRemove(new KeyValuePair<string, PendingEdit>(sessionId, edit));
            throw;
        }
    }
}
