using System.Globalization;
using System.Text.Json;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.SessionServer;

internal sealed partial class SessionAuthority
{
    // Reserve room for the JSON-RPC envelope, session ID, cursor and punctuation.
    const int TranscriptBytes = 2 * 1024 * 1024 - 1024;

    TranscriptPage ReadTranscript(SessionInfo session, int limit, int maxBytes, CancellationToken token,
        long sequence = 0, bool latest = true, bool anchor = false)
    {
        var page = _host.Store.HistoryPage(session.Id, beforeSequence: latest ? sequence : 0,
            afterSequence: latest ? 0 : sequence, limit: limit, maxBytes: maxBytes, token: token,
            oldest: !latest, conversationOnly: true, includeBoundary: anchor);
        if (page == null || !page.Session.ApiManaged || page.Session.Workspace != session.Workspace)
            throw new RpcFault("not_found", -32004);
        return page;
    }

    // Resume anchors include the last row of the snapshot. Continuations exclude the
    // row already shown. Neither is an authorization grant. Check the registry on every read.
    string TranscriptCursor(string id, string order, long sequence, bool anchor = false)
    {
        var scope = Wire.Digest(new { ProfileId, id, order, sequence, anchor });
        return (anchor ? "a" : "p") + sequence.ToString(CultureInfo.InvariantCulture) + "." + scope[..32];
    }

    (long Sequence, bool Anchor, bool Reset) TranscriptPosition(string? cursor, string id, string order)
    {
        if (cursor == null) return (0, false, true);
        int dot = cursor.IndexOf('.');
        bool anchor = cursor.StartsWith('a');
        if (dot > 1 && (!anchor || order == "latest") &&
            long.TryParse(cursor.AsSpan(1, dot - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence) &&
            cursor == TranscriptCursor(id, order, sequence, anchor))
            return (sequence, anchor, false);

        // An older native owner issued offsets. Validate their scope but never reinterpret
        // an offset as a database row ID or continue after a possibly shifted prefix.
        if (dot > 0 && int.TryParse(cursor.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out var offset) &&
            cursor == Cursor(offset, Wire.Digest(new { ProfileId, Id = id, order })))
            return (0, false, true);
        throw new RpcFault("invalid_params");
    }

    static object Preview(ChatMessage message, Dictionary<long, string> inputs, HashSet<long> interrupted)
    {
        int length = Math.Min(65_536, message.Content.Length);
        if (length > 0 && char.IsHighSurrogate(message.Content[length - 1])) length--;
        return new
        {
            row_kind = "message", row_id = message.Sequence, role = message.Role, truncated = true,
            text = message.Content[..length], is_error = message.IsError, interrupted = interrupted.Contains(message.Sequence),
            display_metadata = message.Role == "user" && inputs.TryGetValue(message.Sequence, out var submission)
                ? new { submission_id = submission } : null,
            timestamp = message.Timestamp is { } stamp ? Wire.Seconds(stamp) : (double?)null,
            tool_call_id = message.ToolCallId is { Length: <= 256 } ? message.ToolCallId : null,
            name = message.ToolName is { Length: <= 256 } ? message.ToolName : null
        };
    }

    internal object Transcript(Viewer viewer, JsonElement p, CancellationToken token)
    {
        p.Allow("profile", "session_id", "cursor", "order", "limit", "inline_images", "subagent_id");
        var id = p.Require("session_id");
        var order = p.Text("order") ?? "oldest";
        var limit = p.Number("limit", 100);
        if (order is not ("latest" or "oldest") || limit is 0 or > 500 || p.Flag("inline_images", false))
            throw new RpcFault("invalid_params");
        SessionInfo session;
        long revision;
        lock (_registry.Gate)
        {
            CheckProfile(p);
            if (p.TryGetProperty("subagent_id", out _))
            {
                if (!_allowDelegation) throw new RpcFault("invalid_params");
                return SubagentTranscript(Mounted(viewer, id), p.Require("subagent_id"), order, p.Text("cursor"));
            }
            session = Find(id);
            revision = _registry.State(id).Revision;
        }

        var (sequence, anchor, reset) = TranscriptPosition(p.Text("cursor"), id, order);
        var latest = order == "latest";
        var rows = new List<object>();
        if (anchor && sequence == 0)
            return new { session_id = id, rows, reset, next_cursor = (string?)null };

        // Do not subscribe a previewer, or hold the registry lock while reading and
        // encoding history. An interrupt or approval on another socket can proceed.
        var page = ReadTranscript(session, (int)limit, TranscriptBytes, token, sequence, latest, anchor);
        Dictionary<long, string> inputs;
        HashSet<long> interrupted;
        lock (_registry.Gate)
        {
            CheckProfile(p);
            Find(id);
            if (_registry.State(id).Revision != revision && _registry.RewoundSince(id, revision))
                throw new RpcFault("revision_conflict");
            var userRows = page.Messages.Where(m => m.Role == "user").Select(m => m.Sequence);
            inputs = _registry.InputRows(id, userRows);
            interrupted = _host.Store.InterruptedRows(id, userRows);
        }

        int remaining = TranscriptBytes;
        long edge = page.Reset ? 0 : sequence;
        foreach (var message in latest ? page.Messages.Reverse() : page.Messages)
        {
            token.ThrowIfCancellationRequested();
            var item = page.PreviewSequences.Contains(message.Sequence) ? Preview(message, inputs, interrupted) : Row(message, inputs, interrupted);
            int size = JsonSerializer.SerializeToUtf8Bytes(item).Length + 1;
            if (size > remaining)
            {
                if (rows.Count > 0) break;
                // Escaping can make a row exceed the JSON budget even when its stored
                // UTF-8 fits. Keep the durable ID and advance past the preview exactly once.
                item = Preview(message, inputs, interrupted);
                size = JsonSerializer.SerializeToUtf8Bytes(item).Length + 1;
            }
            rows.Add(item);
            remaining -= size;
            edge = message.Sequence;
        }
        if (latest) rows.Reverse();
        bool finished = latest && !page.HasOlder && rows.Count == page.Messages.Count;
        return new
        {
            session_id = id, rows, reset = reset || page.Reset,
            next_cursor = finished ? null : TranscriptCursor(id, order, edge)
        };
    }
}
