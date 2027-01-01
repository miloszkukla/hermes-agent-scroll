using System.Text.Json;
using Hermes.Application;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.SessionServer;

internal sealed partial class SessionAuthority
{
    QueueUsage RetainedInput()
    {
        var (bytes, count) = _registry.UnmountedBudget(_sessions.ContainsKey);
        foreach (var session in _sessions.Values)
        {
            bytes += session.Pending.Sum(t => t.InputSize) + (session.Current?.InputSize ?? 0) + (session.Current?.DirectSize ?? 0);
            count += session.Pending.Count;
        }
        return new(bytes, count);
    }

    // Every pending row travels in the reconnect snapshot. Bound both the encoded
    // text per session and retained inputs across this owner before admission.
    (byte[] Payload, int TextBytes) PrepareInput(LiveSession state, HeldInput input, Turn? old)
    {
        var textBytes = JsonSerializer.SerializeToUtf8Bytes(input.Text).Length;
        var pendingBytes = state.Pending.Sum(t => t.EncodedTextBytes) + (state.Current?.EncodedTextBytes ?? 0);
        var payload = input.Encode();
        if (pendingBytes - (old?.EncodedTextBytes ?? 0) + textBytes > 1_600_000 ||
            !RetainedInput().Fits(state.Pending.Count, payload.Length, old?.InputSize))
            throw new RpcFault("queue_full");
        return (payload, textBytes);
    }

    object Submit(Viewer viewer, JsonElement p, bool replacing = false)
    {
        if (replacing)
            p.Allow("profile", "session_id", "text", "submission_id", "admission_id", "surface", "attachments",
                "execution_generation", "active_admission_id", "expected_admission_ids", "expected_queue_held");
        else
            p.Allow("profile", "session_id", "text", "submission_id", "input_id", "surface", "attachments", "queued", "interrupt_admission_id",
                "execution_generation", "active_admission_id", "expected_admission_ids", "expected_queue_held");
        var id = p.Require("session_id");
        var state = Mounted(viewer, id);
        var text = p.Text("text", 256 * 1024) ?? throw new RpcFault("invalid_params");
        var replace = replacing ? p.Require("admission_id") : null;
        var interrupt = p.Text("interrupt_admission_id");
        var enqueue = !replacing && (p.TryGetProperty("expected_admission_ids", out _) ||
            p.TryGetProperty("execution_generation", out _) || p.TryGetProperty("active_admission_id", out _) ||
            p.TryGetProperty("expected_queue_held", out _));
        if (enqueue && (!p.Flag("queued", false) || !p.TryGetProperty("expected_admission_ids", out _) || interrupt != null))
            throw new RpcFault("invalid_params");
        if (interrupt != null && string.IsNullOrWhiteSpace(interrupt)) throw new RpcFault("invalid_params");
        var submission = replacing ? p.Require("submission_id") : p.Text("submission_id") ?? p.Text("input_id") ?? Wire.Id();
        var uploads = p.Get("attachments");
        var images = viewer.Images(id, uploads);
        if (string.IsNullOrWhiteSpace(submission) || (string.IsNullOrWhiteSpace(text) && images.Length == 0))
        {
            viewer.ReleaseImages(uploads);
            throw new RpcFault("invalid_params");
        }

        var signature = replacing ? Wire.Digest(new { text, images, replace }) :
            interrupt != null ? Wire.Digest(new { text, images, interrupt }) : Wire.Digest(new { text, images });
        if (_registry.Find(id, submissionId: submission) is { } prior)
        {
            viewer.ReleaseImages(uploads);
            if (prior.Signature != signature) throw new RpcFault(replacing ? "admission_conflict" : "submission_conflict");
            return Observed(prior).Wire(ProfileId);
        }

        RequireKnown(state);
        CheckReviewed(state, p);
        if (enqueue && state.Current == null && !state.Held) throw new RpcFault("queue_changed");
        if (_host.Pause.IsPaused)
        {
            viewer.PauseImages(uploads);
            throw new RpcFault("dispatch_paused");
        }
        viewer.ReleaseImages(uploads);
        if (_registry.HttpActive(id)) throw new RpcFault("session_busy");
        if (Find(id).Archived) throw new RpcFault("session_archived");
        if (!replacing && !enqueue && state.Hold == QueueHold.Recovered) throw new RpcFault("queue_held");
        if (images.Length != 0 && !_host.Settings.Vision) throw new RpcFault("vision_disabled");
        var old = replace == null ? null : Queued(state, Lookup(id, replace), "replace");
        if (_workers.Count >= 32 && state.Current == null && old == null)
            throw new RpcFault("queue_full");
        var (payload, textBytes) = PrepareInput(state, new HeldInput(text, images), old);

        var receipt = _registry.Accept(id, submission, signature, payload, replace);
        var input = new Turn(receipt, text, images, textBytes, payload.Length);
        if (old != null) state.Pending.Remove(old);
        else if (!enqueue) state.Hold = QueueHold.None;
        state.Pending.Add(input);
        // Only a new, successful admission may interrupt its named predecessor.
        if (interrupt != null && state.Current?.Receipt.AdmissionId == interrupt)
            _ = state.Current.Cancel!.CancelAsync();
        StartNext(state);
        PublishPending(state);
        if (old != null) QueueSettled(state, old.Receipt.AdmissionId, "cancelled");
        return input.Receipt.Wire(ProfileId);
    }

    object CheckReceipt(JsonElement p)
    {
        var id = Find(p.Require("session_id")).Id;
        var receipt = Lookup(id, p.Require("admission_id"));
        return receipt.Wire(ProfileId);
    }

    object Cancel(Viewer viewer, JsonElement p)
    {
        var state = Mounted(viewer, p.Require("session_id"));
        CheckReviewed(state, p);
        var receipt = p.Text("admission_id") is { } id
            ? _registry.Find(state.Id, id) : _registry.Find(state.Id, submissionId: p.Require("input_id"));
        if (receipt == null) throw new RpcFault("not_found");
        var queuedOnly = p.Flag("queued_only", false) || p.TryGetProperty("expected_admission_ids", out _);
        if (queuedOnly && receipt.Status != "queued" && receipt.Outcome != "cancelled")
            throw new RpcFault("admission_started");
        if (!queuedOnly && p.TryGetProperty("execution_generation", out _) && receipt.Generation != state.Generation)
            throw new RpcFault("generation_conflict");
        if (state.Pending.FirstOrDefault(t => t.Receipt.AdmissionId == receipt.AdmissionId) is { } turn)
        {
            if (receipt.Status == "started")
            {
                var active = state.Current;
                var transfer = active?.Corrections.Find(c => c.Source == turn);
                if (transfer == null || (active!.Steering?.TryWithdraw(transfer.Committed) != true &&
                    (!transfer.Committed.IsCompletedSuccessfully || transfer.Row != null)))
                    throw new RpcFault("admission_started");
            }
            receipt = _registry.Settle(receipt, "cancelled");
            state.Current?.Corrections.RemoveAll(c => c.Source == turn);
            state.Pending.Remove(turn);
            if (state.Pending.Count == 0) state.Hold = QueueHold.None;
            PublishPending(state);
            QueueSettled(state, receipt.AdmissionId, "cancelled");
        }
        else if (state.Current?.Receipt.AdmissionId == receipt.AdmissionId && state.Current.Cancel is { } cancel)
            _ = cancel.CancelAsync();
        return Observed(receipt).Wire(ProfileId);
    }

    void StartNext(LiveSession state)
    {
        if (state.Held || state.Current != null || state.Pending.Count == 0 || _stopping.IsCancellationRequested)
            return;
        if (_host.Pause.IsPaused || _registry.HasUnresolved(state.Id))
        {
            state.Hold = QueueHold.Recovered;
            return;
        }
        var turn = state.Pending[0];
        turn.Receipt = _registry.Start(turn.Receipt, Wire.Digest(new { text = turn.Text, images = turn.Images }));
        state.Generation = turn.Receipt.Generation!.Value;
        state.Current = turn;
        state.Pending.RemoveAt(0);
        turn.Started = DateTimeOffset.UtcNow;
        turn.Cancel = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        turn.Steering = new TurnSteering();
        var worker = Task.Run(() => RunAsync(state, turn));
        _workers.Add(worker);
        _ = worker.ContinueWith(completed =>
        {
            lock (_registry.Gate) _workers.Remove(completed);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    async Task RunAsync(LiveSession state, Turn turn)
    {
        var status = "complete";
        var outcome = "completed";
        string? failure = null;
        ChatMessage? response = null;
        var cancellation = turn.Cancel!;
        try
        {
            lock (_registry.Gate)
            {
                var chat = Find(state.Id);
                if (chat.Archived) throw new InvalidOperationException();
            }
            var callbacks = new TurnCallbacks(
                Committed: row => Committed(state, turn, row),
                Delta: text => Stream(state, turn, text),
                Approve: (request, token) => ApproveAsync(state, turn, request, token),
                Ask: (question, token) => AskAsync(state, question, token),
                Usage: usage =>
                {
                    lock (_registry.Gate)
                        Emit(state, "session.usage", new { input_tokens = usage.InputTokens, output_tokens = usage.OutputTokens });
                }, Steering: turn.Steering)
            {
                AllowDelegation = _allowDelegation,
                WorkerScope = _allowDelegation ? turn.WorkerScope : null,
                WorkerChanged = _allowDelegation ? worker => WorkerChanged(state, turn, worker) : null
            };
            response = await _host.SendAdmittedAsync(state.Id, turn.Text, callbacks, turn.Images, cancellation.Token,
                unattended: false, accessOverride: _workspace == null ? AccessMode.Chat : AccessMode.Ask, workspaceOnly: true,
                modelOverride: _host.Settings.Model, expectedWorkspace: _workspace);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            status = outcome = "interrupted";
            failure = "The turn was interrupted.";
        }
        catch (Exception)
        {
            status = "error";
            outcome = "failed";
            failure = "The turn failed. Check this API profile’s model, provider settings and connection.";
        }

        turn.Steering!.Dispose();
        lock (_registry.Gate)
        {
            try
            {
                TransferResult[] transfers = [];
                try { transfers = FinishTurn(state, turn, outcome); }
                catch (Exception problem) when (problem is Microsoft.Data.Sqlite.SqliteException or RpcFault)
                {
                    // A worker must still notify the viewer if persistence failed at the last
                    // step. Keep further inputs on hold until the operator can inspect the chat.
                    try { _registry.MarkUncertain(state.Id); }
                    catch (Microsoft.Data.Sqlite.SqliteException) { }
                    state.Pending.RemoveAll(t => t.Receipt.Status == "started");
                    if (state.Pending.Count == 0) state.Hold = QueueHold.None;
                    else state.Hold = QueueHold.Recovered;
                    status = "error";
                    failure = "Could not save this turn’s receipt. Check the stored chat before sending again.";
                }
                // A local operator can resume dispatch as soon as the completion reaches a
                // viewer. Capture the hold before that notification, including returned steering.
                if (!state.Held && state.Pending.Count != 0 && _host.Pause.IsPaused)
                {
                    state.Hold = QueueHold.Recovered;
                    PublishPending(state);
                }
                Emit(state, "turn.finishing", new { });
                Emit(state, "message.complete", new
                {
                    text = response?.Content ?? turn.Partial.ToString(), status, error = failure,
                    partial = status != "complete" && turn.Partial.Length != 0
                });
                foreach (var transfer in transfers)
                    if (transfer.Outcome != null)
                        QueueSettled(state, transfer.Receipt.AdmissionId, transfer.Outcome == "steered" ? "steered" : "cancelled");
            }
            finally
            {
                state.Current = null;
                cancellation.Dispose();
            }
            StartNext(state);
            PublishPending(state);
        }
    }

    void Stream(LiveSession state, Turn turn, string text)
    {
        lock (_registry.Gate)
        {
            var offset = turn.Partial.Length;
            turn.Partial.Append(text);
            Emit(state, "message.delta", new { text, turn_id = turn.Receipt.AdmissionId, segment = turn.Segment, offset });
        }
    }

    void Committed(LiveSession state, Turn turn, ChatMessage row)
    {
        lock (_registry.Gate)
        {
            if (row.Role == "assistant" && !row.IsError)
                foreach (var correction in turn.Corrections)
                    if (correction.Row is { } input && input.Sequence < row.Sequence) correction.Answered = true;
            switch (row.Role)
            {
                case "user":
                    if (turn.StoredResponse is { } previous)
                    {
                        Interim(state, turn, previous);
                        turn.StoredResponse = null;
                    }
                    var submission = turn.Corrections.Find(c => c.Row?.Sequence == row.Sequence)?.Submission ?? turn.Receipt.SubmissionId;
                    _registry.RecordInput(state.Id, row.Sequence, submission);
                    Emit(state, "message.start", new
                    {
                        turn_id = turn.Receipt.AdmissionId, user_text = row.Content, user_submission_id = submission
                    });
                    break;
                case "assistant" when row.ToolCalls is { Count: > 0 } calls:
                    Interim(state, turn, row);
                    foreach (var call in calls)
                        Emit(state, "tool.start", new { tool_id = call.Id, name = call.Name, args_text = call.Arguments });
                    break;
                case "assistant":
                    turn.StoredResponse = row;
                    // A plain final reply hands back only direct corrections. Unread
                    // transfers keep their FIFO places until this execution settles.
                    foreach (var correction in turn.Corrections)
                        if (correction.Source != null && !correction.Committed.IsCompleted)
                            turn.Steering!.TryWithdraw(correction.Committed);
                    break;
                case "tool":
                    if (_allowDelegation && row.ToolName == "delegate_task")
                    {
                        // A fast batch can finish before its asynchronous lifecycle
                        // notifications. Settle each worker before the parent tool.
                        foreach (var worker in _host.Workers(state.Id, turn.WorkerScope))
                            if (worker.FinishedAt != null) WorkerChanged(state, turn, worker);
                    }
                    Emit(state, "tool.complete", new
                    {
                        tool_id = row.ToolCallId, name = row.ToolName, result_text = row.Content,
                        result = new { is_error = row.IsError }
                    });
                    if (!row.IsError && row.ToolName is "todo_list" or "todo" && TodoState(state.Id) is { } plan)
                        Emit(state, "todo.updated", plan);
                    break;
            }
        }
    }

    void Interim(LiveSession state, Turn turn, ChatMessage row)
    {
        if (row.Content.Length > 0)
            Emit(state, "message.interim", new
            {
                text = row.Content, already_streamed = turn.Partial.Length != 0,
                turn_id = turn.Receipt.AdmissionId, segment = turn.Segment
            });
        turn.Segment++;
        turn.Partial.Clear();
    }

    async Task<bool> ApproveAsync(LiveSession state, Turn turn, ApprovalRequest request, CancellationToken token)
    {
        var delegation = request.ToolName == "delegate_task";
        if (_workspace == null || (delegation ? !_allowDelegation : request.ToolName is not ("write_file" or "patch")))
            return false;
        if (delegation && _host.Pause.IsPaused) return false;
        var answer = await QuestionAsync(state, "approval", id => new
        {
            kind = "approval", prompt_id = id, execution_generation = state.Generation, choices = new[] { "once", "deny" },
            title = request.ToolName, description = request.Description, command = request.Details, timeout_s = 300
        }, token, turn);
        if (answer != "once") return false;
        lock (_registry.Gate)
            return Active(state, turn) && !token.IsCancellationRequested && (!delegation || !_host.Pause.IsPaused);
    }

    Task<string?> AskAsync(LiveSession state, Question question, CancellationToken token) =>
        QuestionAsync(state, "clarify", id => new
        {
            kind = "clarify", prompt_id = id, execution_generation = state.Generation, question = question.Text,
            choices = question.Choices, multi_select = question.Multiple, timeout_s = 300
        }, token);

    async Task<string?> QuestionAsync(LiveSession state, string kind, Func<string, object> payload, CancellationToken token,
        Turn? turn = null)
    {
        var id = Wire.Id();
        var prompt = new Prompt(id, kind, payload(id), new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_registry.Gate)
        {
            if (token.IsCancellationRequested || state.Question != null || (turn != null && !Active(state, turn))) return null;
            state.Question = prompt;
            Emit(state, kind + ".request", prompt.Payload);
        }
        try
        {
            var answer = await prompt.Answer.Task.WaitAsync(TimeSpan.FromMinutes(5), token);
            return string.IsNullOrWhiteSpace(answer) ? null : answer;
        }
        catch (TimeoutException) { return null; }
        finally
        {
            lock (_registry.Gate)
            {
                if (state.Question?.Id == id)
                {
                    state.Question = null;
                    Emit(state, kind + ".settled", new { prompt_id = id, execution_generation = state.Generation });
                }
            }
        }
    }
}
