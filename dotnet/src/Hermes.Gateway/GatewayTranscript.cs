using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Gateway;

/// <summary>Opaque, single-mount handle to the next older page. A cancelled read can be retried.</summary>
public sealed class GatewayTranscriptCursor
{
    public string SessionId { get; }
    internal string Value { get; }

    internal GatewayTranscriptCursor(string sessionId, string value) =>
        (SessionId, Value) = (sessionId, value);
}

/// <summary>Rows are always in display order. A reset requires a fresh snapshot instead of a prepend.</summary>
public sealed record GatewayTranscriptPage(string SessionId, IReadOnlyList<ChatMessage> Messages,
    IReadOnlyDictionary<long, string> SubmissionIds, GatewayTranscriptCursor? OlderCursor, bool Reset)
{
    public IReadOnlySet<long> PreviewSequences { get; init; } = FrozenSet<long>.Empty;
    public IReadOnlySet<long> InterruptedSequences { get; init; } = FrozenSet<long>.Empty;
}

public sealed partial class GatewayClient
{
    // Keep handles and durable row identities, never entire pages. Row IDs can go backwards after
    // compaction and a tool projection can have no ID at all. The cursor is the ordering authority.
    sealed class TranscriptWindow
    {
        readonly HashSet<string> _cursors = new(StringComparer.Ordinal);
        readonly HashSet<(string Role, long Id)> _rows = [];
        readonly HashSet<string> _inputs;
        readonly StringBuilder _partial = new();
        const int PartialLimit = 1024 * 1024;
        long _generation;
        public readonly int Limit;
        public GatewayTranscriptCursor? Older { get; private set; }
        public bool Reading;
        public string? Partial(long generation) => _generation == generation && _partial.Length > 0 ? _partial.ToString() : null;

        public TranscriptWindow(int limit, string? anchor, GatewayTranscriptPage page, GatewaySnapshot snapshot)
        {
            Limit = limit;
            _generation = snapshot.ExecutionGeneration;
            _inputs = page.SubmissionIds.Values.ToHashSet(StringComparer.Ordinal);
            if (anchor != null) _cursors.Add(anchor);
            if (snapshot.PartialAssistant != null) AppendPartial(snapshot.PartialAssistant);
            Advance(page);
        }

        void AppendPartial(string text)
        {
            // This cache is only used when the owner cannot restore an active partial itself.
            if (_partial.Length > PartialLimit) return;
            int count = Math.Min(text.Length, PartialLimit - _partial.Length);
            if (count < text.Length && count > 0 && char.IsHighSurrogate(text[count - 1])) count--;
            _partial.Append(text, 0, count);
            if (count < text.Length) _partial.Append("\n[Stream preview truncated]");
        }

        public void Invalidate()
        {
            Older = null;
            _cursors.Clear();
            _rows.Clear();
        }

        public void Advance(GatewayTranscriptPage page)
        {
            if (page.OlderCursor is { } cursor && !_cursors.Add(cursor.Value))
                throw new InvalidDataException("Repeated gateway transcript cursor. Refresh the chat.");
            foreach (var row in page.Messages)
                if (row.Sequence > 0 && !_rows.Add((row.Role, row.Sequence)))
                    throw new InvalidDataException("Overlapping gateway transcript pages. Refresh the chat.");
            Older = page.OlderCursor;
            if (Older == null) Invalidate();
        }

        public GatewayEvent Observe(GatewayEvent item, long generation)
        {
            if (item.IsQueueSettlement) return item;
            if (generation != _generation || item.Type is "message.start" or "message.interim" or "message.complete" or "error")
                _partial.Clear();
            _generation = generation;
            if (item.Type == "message.delta") AppendPartial(item.Text);
            // An unanchored owner may already have committed this user row between resume and
            // transcript. Keep the start notification and its submission ID without a second bubble.
            if (item.Type == "message.start" && item.Payload.String("user_submission_id") is { } id && _inputs.Remove(id))
                return item with { Text = "" };
            return item;
        }
    }

    /// <summary>Attach normally but read only the newest page. Legacy owners retain full resume behavior.
    /// beforeEvents may enqueue the finished snapshot on a UI dispatcher before live callbacks resume.
    /// It runs synchronously under the event projection lock and must not wait on the gateway.</summary>
    public Task<GatewaySnapshot> ResumeRecentAsync(string sessionId, int limit = 100,
        CancellationToken cancellationToken = default, Action<GatewaySnapshot>? beforeEvents = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (sessionId.Length > 256 || sessionId.Any(char.IsControl))
            throw new ArgumentException("Invalid gateway session ID.", nameof(sessionId));
        if (limit is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(limit));
        cancellationToken.ThrowIfCancellationRequested();
        bool paging = Connection.TranscriptPaging;
        return MountAsync("session.resume",
            new { session_id = sessionId, source = "desktop", omit_messages = paging ? true : (bool?)null },
            cancellationToken, pageLimit: paging ? limit : 0, beforeEvents: beforeEvents, requestedId: sessionId);
    }

    /// <summary>Read earlier stored rows without resubscribing or blocking live event delivery.</summary>
    public async Task<GatewayTranscriptPage> ReadOlderAsync(GatewayTranscriptCursor cursor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        cancellationToken.ThrowIfCancellationRequested();
        var connection = Connection;
        var state = Session(cursor.SessionId);
        var history = state.History ?? throw StaleTranscript();
        void Check()
        {
            if (connection != _connection || !connection.IsOpen || _sessions.GetValueOrDefault(state.Id) != state ||
                !ReferenceEquals(history.Older, cursor))
                throw StaleTranscript();
        }

        lock (state)
        {
            Check();
            if (history.Reading) throw new InvalidOperationException("An earlier page is already loading.");
            history.Reading = true;
        }
        try
        {
            var page = await LatestAsync(connection, state.Id, history.Limit, cursor.Value, cancellationToken,
                beforeSend: () => { lock (state) Check(); })
                .ConfigureAwait(false);
            lock (state)
            {
                Check();
                try { history.Advance(page); }
                catch (InvalidDataException)
                {
                    history.Invalidate();
                    throw;
                }
                return page;
            }
        }
        finally { lock (state) history.Reading = false; }
    }

    static InvalidOperationException StaleTranscript() =>
        new("This history cursor is no longer current. Refresh the chat.");

    static string? TranscriptCursor(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 1024 } cursor ||
            cursor.Any(c => c is < '!' or > '~'))
            throw new InvalidDataException("Invalid gateway transcript cursor.");
        return cursor;
    }

    static ChatMessage TranscriptMessage(JsonElement row, HashSet<long> previews)
    {
        var message = GatewayJson.Message(row);
        if (message.Role == "tool" && message.Content.Length == 0 && row.String("context") is { } context)
            message = message with { Content = context };
        if (row.Flag("truncated"))
        {
            if (message.Sequence > 0) previews.Add(message.Sequence);
            else message = message with { Content = message.Content + "\n[Preview only]" };
        }
        return message;
    }

    async Task<GatewayTranscriptPage> LatestAsync(GatewayConnection connection, string sessionId,
        int limit, string? cursor, CancellationToken token, Action? beforeSend = null)
    {
        var data = await connection.RequestAsync("session.transcript",
            new { session_id = sessionId, order = "latest", limit, cursor }, token, beforeSend).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (connection != _connection || !connection.IsOpen) throw StaleTranscript();
        if (data.String("session_id") != sessionId || data.Get("profile_id").ValueKind != JsonValueKind.Undefined &&
            data.String("profile_id") != ProfileId || data.Get("subagent_id").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new InvalidDataException("The transcript belongs to a different gateway session.");

        var rows = data.Get("rows");
        // Main includes up to 64 additional results with the call that made them.
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > limit + 64 ||
            data.Get("reset").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            data.Get("next_cursor").ValueKind == JsonValueKind.Undefined)
            throw new InvalidDataException("Invalid gateway transcript page.");
        if (cursor != null && data.Flag("reset"))
            return new(sessionId, [], FrozenDictionary<long, string>.Empty, null, true);

        var next = TranscriptCursor(data.Get("next_cursor"));
        if (next != null && (rows.GetArrayLength() == 0 || next == cursor))
            throw new InvalidDataException("The gateway transcript cursor did not advance.");
        var submissions = new Dictionary<long, string>();
        var previews = new HashSet<long>();
        var interrupted = new HashSet<long>();
        var messages = TranscriptRows(rows, previews, submissions, interrupted);
        // Consumers reconcile recent sends by taking the last IDs in display order.
        return new(sessionId, messages, submissions.AsReadOnly(),
            next == null ? null : new GatewayTranscriptCursor(sessionId, next), false)
        {
            PreviewSequences = previews.ToFrozenSet(),
            InterruptedSequences = interrupted.ToFrozenSet()
        };
    }

    static IReadOnlyList<ChatMessage> TranscriptRows(JsonElement rows, HashSet<long> previews,
        Dictionary<long, string>? submissions = null, HashSet<long>? interrupted = null)
    {
        var messages = new List<ChatMessage>();
        foreach (var row in rows.EnumerateArray())
        {
            if (!GatewayJson.Visible(row)) continue;
            var kind = row.String("row_kind");
            var role = row.String("role");
            if (kind is not ("message" or "compaction") || kind == "compaction" && role != "system" ||
                role is not ("user" or "assistant" or "tool" or "system" or "developer") ||
                row.Get("row_id").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && row.Long("row_id") is not > 0)
                throw new InvalidDataException("Invalid gateway transcript row.");
            if (kind != "compaction" && role is "system" or "developer") continue;
            if (submissions != null) GatewayJson.ReadSubmission(row, submissions, interrupted);
            messages.Add(TranscriptMessage(row, previews));
        }
        return messages.AsReadOnly();
    }
}
