using System.Globalization;
using System.Text.Json;
using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.SessionServer;

internal sealed partial class SessionAuthority
{
    object Create(Viewer viewer, JsonElement p)
    {
        p.Allow("profile", "request_id", "title", "source", "model", "cwd", "client", "cols");
        var source = p.Text("source") ?? "cli";
        if (source is not ("cli" or "tui" or "gui" or "oneshot")) throw new RpcFault("invalid_source");
        if (p.Text("cwd", 4096) is { } cwd && (_workspace == null || !Path.IsPathFullyQualified(cwd) ||
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd)) != _workspace))
            throw new RpcFault("workspace_not_allowed");
        var title = p.Text("title");
        var model = p.Text("model");
        if (model != null && model != _host.Settings.Model) throw new RpcFault("model_not_available");
        var request = p.Text("request_id");
        if (request != null && string.IsNullOrWhiteSpace(request)) throw new RpcFault("invalid_params");
        var signature = Wire.Digest(new { source, title, model, workspace = _workspace });
        var session = _registry.Create(title, model, _workspace, source, request, signature);
        return Mount(viewer, Find(session.Id), false);
    }

    object Info(SessionInfo chat)
    {
        var meta = _registry.State(chat.Id);
        return new
        {
            desktop_protocol = Wire.Protocol, source = meta.Source, model = _host.Settings.Model, lazy = false,
            profile_id = ProfileId, profile_name = _host.Profile.Name, cwd = chat.Workspace,
            provider = _host.Settings.Protocol.ToString(), context_length = _host.Settings.ContextWindow,
            title = chat.Title, archived = chat.Archived, started_at = Wire.Seconds(chat.CreatedAt),
            last_active_at = Wire.Seconds(chat.UpdatedAt)
        };
    }

    internal object ContextBreakdown(Viewer viewer, JsonElement p, CancellationToken token)
    {
        p.Allow("profile", "session_id");
        var id = p.Require("session_id");
        void Authorize()
        {
            lock (_registry.Gate)
            {
                CheckProfile(p);
                Find(id);
            }
        }

        // Counting a long transcript must not block other sessions or an interrupt.
        // Check the registry again before returning in case access changed during the read.
        Authorize();
        var report = _host.ContextBreakdown(id, token,
            accessOverride: _workspace == null ? AccessMode.Chat : AccessMode.Ask, workspaceOnly: true,
            expectedWorkspace: _workspace, allowDelegation: _allowDelegation);
        Authorize();
        var occupied = Math.Min(report.ContextUsed, report.ContextMax);
        var result = new Dictionary<string, object>
        {
            ["categories"] = report.Categories.Select(c =>
                new { id = c.Id, label = c.Label, color = c.Color, tokens = c.Tokens }),
            ["context_max"] = report.ContextMax, ["context_used"] = occupied,
            ["context_percent"] = report.ContextMax == 0 ? 0 : (int)Math.Round(100d * occupied / report.ContextMax),
            ["estimated_total"] = report.EstimatedTotal,
            ["context_estimated"] = report.ContextEstimated, ["context_source"] = report.ContextSource,
            ["model"] = ""
        };
        // Upstream validates a closed response shape. Extend only for a viewer that opted in.
        if (viewer.ContextBudget && report.HasBudgetDetails)
            result["budget"] = new
            {
                output_reserve = report.OutputReserve, input_window = report.InputWindow,
                headroom = report.Headroom, threshold = report.Threshold, tool_tokens = report.ToolTokens,
                tool_count = report.ToolCount, active_messages = report.ActiveMessages,
                visible_messages = report.VisibleMessages, compressions = report.Compressions,
                compacted_messages = report.CompactedMessages, threshold_reached = report.ThresholdReached,
                over_budget = report.OverBudget, dynamic_tools_excluded = report.DynamicToolsExcluded,
                prompt_estimated = report.PromptEstimated
            };
        return result;
    }

    static object Row(ChatMessage message, Dictionary<long, string> inputs, long? rewindBoundary = null)
    {
        var text = message.Content;
        if (message.Attachments is { Count: > 0 } attachments)
            text += (text.Length == 0 ? "" : "\n") + string.Join("\n", attachments.Select(file => $"[image: {file.Name}]"));
        return new
        {
            row_kind = "message", row_id = message.Sequence, role = message.Role, text,
            attachment_count = message.Attachments?.Count ?? 0,
            compacted = message.Role == "user" && rewindBoundary is long boundary ? message.Sequence <= boundary : (bool?)null,
            display_metadata = message.Role == "user" && inputs.TryGetValue(message.Sequence, out var submission)
                ? new { submission_id = submission } : null,
            timestamp = message.Timestamp is { } stamp ? Wire.Seconds(stamp) : (double?)null,
            tool_call_id = message.ToolCallId, name = message.ToolName, is_error = message.IsError,
            reasoning = message.Reasoning, tool_calls = message.ToolCalls?.Select(call =>
                new { id = call.Id, type = "function", function = new { name = call.Name, arguments = call.Arguments } })
        };
    }

    ChatMessage[] Visible(string id) =>
        _host.Store.Messages(id).Where(item => item.Role is "user" or "assistant" or "tool").ToArray();

    object? TodoState(string id) => _host.SavedPlan(id) is { } plan ? new
    {
        revision = plan.Revision,
        todos = plan.Items.Select(item => new { id = item.Id, content = item.Content, status = item.Status, parent = item.Parent })
    } : null;

    object Mount(Viewer viewer, SessionInfo chat, bool omit)
    {
        var state = GetOrCreate(chat.Id);
        var current = state.Current;
        var messages = new List<object>();
        var plan = TodoState(chat.Id);
        ChatMessage? last;
        int count;
        if (omit)
        {
            // Read the count and the durable end in one snapshot, even for an empty chat.
            var end = ReadTranscript(chat, limit: 1, maxBytes: 128, token: _stopping.Token);
            count = end.Session.MessageCount;
            last = end.Messages.LastOrDefault();
        }
        else
        {
            var rows = Visible(chat.Id);
            count = rows.Length;
            last = rows.LastOrDefault();
            var inputs = _registry.InputRows(chat.Id);
            var rewindBoundary = _host.Store.ApiRewindBoundary(chat.Id, chat.Workspace);
            var bytes = plan == null ? 0 : JsonSerializer.SerializeToUtf8Bytes(plan).Length;
            foreach (var row in rows)
            {
                var item = Row(row, inputs, rewindBoundary);
                bytes += JsonSerializer.SerializeToUtf8Bytes(item).Length;
                if (bytes > 5 * 1024 * 1024)
                {
                    messages.Clear();
                    omit = true;
                    break;
                }
                messages.Add(item);
            }
        }
        // The store commit can win the race with its Committed callback at the registry lock.
        var partial = current is { StoredResponse: null, Partial.Length: > 0 } && last?.Role != "assistant"
            ? current.Partial.ToString() : null;
        if (!omit && partial != null)
            messages.Add(new { role = "assistant", text = partial, streaming = true });
        var meta = _registry.State(chat.Id);
        StopSide(chat.Id, viewer);
        var subscription = state.Subscriptions[viewer] = Wire.Id();
        var snapshot = new Dictionary<string, object?>
        {
            ["session_id"] = chat.Id, ["stored_session_id"] = chat.Id, ["messages"] = messages,
            ["messages_omitted"] = omit, ["message_count"] = count, ["running"] = Running(chat.Id),
            ["turn_started_at"] = current == null ? null : Wire.Seconds(current.Started),
            ["authority_epoch"] = Epoch, ["replay_epoch"] = state.ReplayEpoch, ["last_sequence"] = state.Sequence,
            ["subscription_id"] = subscription, ["revision"] = meta.Revision, ["execution_generation"] = state.Generation,
            ["pending"] = Pending(state, meta.Source), ["queue_held"] = state.Held,
            ["prompts"] = state.Question == null ? Array.Empty<object>() : [state.Question.Payload],
            ["info"] = Info(chat), ["todo_state"] = plan
        };
        if (omit)
        {
            snapshot["transcript_cursor"] = TranscriptCursor(chat.Id, "latest", last?.Sequence ?? 0, anchor: true);
            if (Running(chat.Id)) snapshot["partial_assistant"] = partial ?? "";
        }
        return snapshot;
    }

    static string Cursor(int offset, string key) =>
        offset.ToString(CultureInfo.InvariantCulture) + "." + Wire.Digest(new { key, offset })[..24];

    static int ReadCursor(string? cursor, string key)
    {
        if (cursor == null) return 0;
        if (int.TryParse(cursor.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var offset) &&
            cursor == Cursor(offset, key)) return offset;
        throw new RpcFault("invalid_cursor");
    }

    object List(JsonElement p)
    {
        var scope = p.Text("scope") ?? "live";
        var limit = p.Number("limit", 200);
        if (scope is not ("live" or "stored") || limit is 0 or > 500) throw new RpcFault("invalid_params");
        var query = p.Text("query", 200) ?? p.Text("title", 200) ?? "";
        var key = Wire.Digest(new { ProfileId, scope, query, _workspace });
        var offset = ReadCursor(p.Text("cursor"), key);
        var page = _registry.List(limit: int.MaxValue)
            .Where(s => Allowed(s) && (scope != "live" || Running(s.Id) ||
                (_sessions.TryGetValue(s.Id, out var state) && state.Subscriptions.Count > 0)))
            .Where(s => s.Title.Contains(query, StringComparison.OrdinalIgnoreCase) || s.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Skip(offset).Take((int)limit + 1).ToArray();
        var unread = page.Length > 0 ? PickerUnread() : null;
        var sessions = page.Take((int)limit).Select(s => new
        {
            session_id = s.Id, id = s.Id, title = s.Title, model = _host.Settings.Model, source = _registry.State(s.Id).Source,
            started_at = Wire.Seconds(s.CreatedAt), last_active_at = Wire.Seconds(s.UpdatedAt),
            message_count = Math.Max(0, s.MessageCount - 1), running = Running(s.Id), pinned = s.Pinned, cwd = s.Workspace,
            unread = unread != null && unread.TryGetValue(s.Id, out var run) && _registry.JobRunId(s.Id) == run
        }).ToArray();
        return new { scope, sessions, next_cursor = page.Length > limit ? Cursor(offset + (int)limit, key) : null };
    }

    void Emit(LiveSession state, string type, object payload, string? settledAdmissionId = null)
    {
        var item = JsonSerializer.SerializeToElement(new
        {
            type, payload, session_id = state.Id, seq = ++state.Sequence, replay_epoch = state.ReplayEpoch,
            execution_generation = settledAdmissionId == null ? state.Generation : (long?)null, authority_epoch = Epoch,
            admission_id = settledAdmissionId ?? state.Current?.Receipt.AdmissionId
        });
        var frame = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", method = "event", @params = item });
        state.History.Enqueue((item, frame.Length));
        state.HistorySize += frame.Length;
        while (state.HistorySize > 1024 * 1024 || state.History.Count > 1024)
            state.HistorySize -= state.History.Dequeue().Size;
        foreach (var viewer in state.Subscriptions.Keys) viewer.Enqueue(frame);
    }

    object Replay(JsonElement p)
    {
        var id = Find(p.Require("session_id")).Id;
        if (!_sessions.TryGetValue(id, out var state)) throw new RpcFault("not_found");
        var after = p.Number("last_sequence", p.Number("last_seen", 0));
        var truncated = after < state.Sequence - state.History.Count || after > state.Sequence ||
            (p.Text("replay_epoch") is { } prior && prior != state.ReplayEpoch);
        var limit = p.Number("max_bytes", Wire.FrameLimit);
        var events = new List<JsonElement>();
        if (!truncated)
        {
            var remaining = limit;
            foreach (var (item, size) in state.History)
            {
                if (item.Number("seq") <= after) continue;
                if (events.Count > 0 && size > remaining) break;
                remaining -= size;
                events.Add(item);
            }
        }
        return new
        {
            events, latest_seq = state.Sequence, last_sequence = truncated ? state.Sequence : after + events.Count,
            epoch = state.ReplayEpoch, replay_epoch = state.ReplayEpoch, truncated, snapshot_required = truncated,
            count = events.Count, more = !truncated && after + events.Count < state.Sequence
        };
    }
}
