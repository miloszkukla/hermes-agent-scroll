using System.Text.Json;

namespace Hermes.SessionServer;

internal sealed partial class SessionAuthority
{
    object Mutate(Viewer viewer, JsonElement p)
    {
        var id = p.Require("session_id");
        var state = Mounted(viewer, id);
        var operation = p.Require("operation");
        var payload = p.Get("payload");
        var request = p.Require("request_id");
        if (operation == "rewind") return Rewind(state, p, payload, request);
        var signature = Wire.Digest(p);
        if (_registry.PreviousEdit(id, request, signature) is { } previous) return previous;
        if (p.Text("expected_subscription_id") is { } subscription && subscription != state.Subscriptions[viewer])
            throw new RpcFault("selection_changed");
        var meta = _registry.State(id);
        if (p.Number("expected_revision") != meta.Revision) throw new RpcFault("revision_conflict");
        if (operation is not ("rename" or "archive" or "sidebar") && p.Number("expected_generation") != state.Generation)
            throw new RpcFault("generation_conflict");
        if (operation is not ("rename" or "sidebar") && (Running(id) || state.Pending.Count != 0))
            throw new RpcFault("session_busy");
        if (operation is "model" or "branch" || operation == "archive" && payload.Flag("archived")) RequireKnown(state);

        var result = new Dictionary<string, object?>
        {
            ["session_id"] = id, ["operation"] = operation, ["revision"] = meta.Revision + 1
        };
        Action change;
        switch (operation)
        {
            case "rename":
                payload.Allow("title");
                var title = AvailableName(payload.Require("title"), id);
                result["title"] = title;
                change = () => _host.Store.Rename(id, title);
                break;
            case "archive":
                payload.Allow("archived");
                var archived = payload.Flag("archived");
                result["archived"] = archived;
                change = () =>
                {
                    _host.Store.Archive(id, archived);
                    if (archived) StopSide(id);
                };
                break;
            case "sidebar":
                payload.Allow("pinned");
                var pinned = payload.Flag("pinned");
                result["pinned"] = pinned;
                change = () => _host.Store.Pin(id, pinned);
                break;
            case "model":
                payload.Allow("model");
                var model = payload.Require("model");
                if (model != _host.Settings.Model) throw new RpcFault("model_not_available");
                result["model"] = model;
                change = () => _host.Store.SetModel(id, model);
                break;
            case "branch":
                payload.Allow("title", "through_message_id");
                var parent = Find(id);
                if (parent.Archived) throw new RpcFault("session_archived");
                var childTitle = payload.Text("title") is { } supplied ? AvailableName(supplied) : NextBranchName(parent.Title);
                long? through = payload.TryGetProperty("through_message_id", out _) ? payload.Number("through_message_id") : null;
                try { _host.Store.ValidateApiBranch(id, parent.Workspace, through); }
                catch (InvalidOperationException) { throw new RpcFault("incomplete_tool_call"); }
                result["execution_generation"] = meta.Generation;
                change = () => result["branched_session_id"] = _registry.Branch(id, through, childTitle).Id;
                break;
            default:
                throw new RpcFault("unsupported_operation");
        }
        _registry.RememberEdit(id, request, signature);
        change();
        var value = JsonSerializer.SerializeToElement(result);
        _registry.FinishEdit(id, request, meta.Revision + 1, value);
        Emit(state, "session.updated", value);
        return value;
    }

    object Slash(Viewer viewer, JsonElement p)
    {
        var id = p.Require("session_id");
        var state = Mounted(viewer, id);
        var chat = Find(id);
        var output = p.Require("command").Trim().TrimStart('/').ToLowerInvariant() switch
        {
            "status" => $"**Hermes Gateway Status**\n\n**Session ID:** {id}\n**Model:** {chat.Model}\n" +
                $"**State:** {(Running(id) ? "Running" : "Idle")}\n**Queued:** {state.Pending.Count}",
            "usage" or "cost" => $"Input tokens: {chat.InputTokens}\nOutput tokens: {chat.OutputTokens}",
            "model" => chat.Model ?? "No model selected",
            "help" => "/status · /model · /usage · /help",
            _ => throw new RpcFault("unknown_command")
        };
        return new { type = "exec", output };
    }

    Dictionary<string, object?> Handle(LiveSession state) => new()
    {
        ["ref"] = new { profile_id = ProfileId, session_id = state.Id },
        ["instance_id"] = InstanceId, ["authority_epoch"] = Epoch,
        ["revision"] = _registry.State(state.Id).Revision, ["execution_generation"] = state.Generation,
        ["execution_state"] = state.Question != null ? "waiting" : Running(state.Id) ? "running" : "idle"
    };

    LiveSession Control(Viewer viewer, JsonElement p)
    {
        var state = Mounted(viewer, p.Require("session_id"));
        CheckTurn(state, p);
        return state;
    }

    object Interrupt(Viewer viewer, JsonElement p)
    {
        var state = Control(viewer, p);
        if (_registry.HttpActive(state.Id)) throw new RpcFault("session_busy");
        var hold = p.Flag("hold_queue", false) && state.Pending.Count != 0;
        if (state.Current?.Cancel is { } cancel) _ = cancel.CancelAsync();
        if (hold && state.Hold != QueueHold.Recovered) state.Hold = QueueHold.Stored;
        PublishPending(state);
        return Handle(state);
    }

    object Steer(Viewer viewer, JsonElement p)
    {
        p.Allow("profile", "session_id", "execution_generation", "active_admission_id", "expected_queue_held", "text");
        var state = Control(viewer, p);
        var text = p.Require("text", 256 * 1024);
        RequireKnown(state);
        RequireDispatch();
        if (state.Current is { Cancel.IsCancellationRequested: false, Steering: { } inbox } active &&
            RetainedInput().Bytes + text.Length <= QueueUsage.InputBudget && inbox.TrySubmit(text, out var committed))
        {
            var submission = Wire.Id();
            active.Corrections.Add(new Correction(submission, committed, null));
            active.DirectSize += text.Length;
            return new
            {
                status = "queued", text, submission_id = submission,
                execution_generation = state.Generation, authority_epoch = Epoch
            };
        }
        return new
        {
            status = "rejected", delivered = false, text,
            execution_generation = state.Generation, authority_epoch = Epoch
        };
    }

    object ResumeQueue(Viewer viewer, JsonElement p)
    {
        var state = Mounted(viewer, p.Require("session_id"));
        CheckReviewed(state, p);
        RequireKnown(state);
        if (!state.Held) return Handle(state);
        RequireDispatch();
        EnsureCapacity(state);
        state.Hold = QueueHold.None;
        StartNext(state);
        PublishPending(state);
        return Handle(state);
    }

    object Respond(Viewer viewer, string method, JsonElement p)
    {
        var state = Control(viewer, p);
        var id = p.Require("prompt_id");
        if (state.Answered == id) return new { prompt_id = id, status = "already_resolved" };
        if (state.Question is not { } prompt || prompt.Id != id || method != prompt.Kind + ".respond")
            throw new RpcFault("prompt_expired");
        string answer;
        if (prompt.Kind == "approval")
        {
            answer = p.Require("choice");
            if (answer is not ("once" or "deny")) throw new RpcFault("invalid_choice");
        }
        else answer = p.Text("answer", 64 * 1024) ?? throw new RpcFault("invalid_params");
        if (!prompt.Answer.TrySetResult(answer)) throw new RpcFault("prompt_expired");
        state.Answered = id;
        state.Question = null;
        Emit(state, prompt.Kind + ".settled", new { prompt_id = id, execution_generation = state.Generation });
        return new { prompt_id = id, status = "resolved" };
    }
}
