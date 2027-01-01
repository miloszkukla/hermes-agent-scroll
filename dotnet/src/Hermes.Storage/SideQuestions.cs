using System.Text;
using Hermes.Context;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

/// <summary>A detached, text-only view. LastSequence is the committed visible tail, including omitted rows.</summary>
internal sealed class SideQuestionSnapshot(SessionStore owner, SessionInfo session, SessionRoute? route,
    IReadOnlyList<ChatMessage> messages, long lastSequence, bool truncated, long revision)
{
    private int _claimed;
    internal SessionInfo Session { get; } = session;
    internal SessionRoute? Route { get; } = route;
    internal IReadOnlyList<ChatMessage> Messages { get; } = messages;
    internal long LastSequence { get; } = lastSequence;
    internal bool Truncated { get; } = truncated;
    internal long Revision { get; } = revision;

    internal bool Claim(SessionStore source) => ReferenceEquals(owner, source) && Interlocked.Exchange(ref _claimed, 1) == 0;
}

public sealed partial class SessionStore
{
    private const int SideRowLimit = 128, SideRowBytes = 64 * 1024, SideTotalBytes = 256 * 1024;
    private static readonly UTF8Encoding SideText = new(false, true);

    // Keep profile, route, head and text on one read transaction even when a second client
    // appends, compacts or rewinds. No draft, tool receipt or hidden replay prompt is read.
    internal SideQuestionSnapshot ReadSideQuestion(string id, bool apiManaged = false,
        string? expectedWorkspace = null, CancellationToken token = default) => ReadTranscript(token, tx =>
    {
        var (session, route) = SideDestination(tx, id, apiManaged, expectedWorkspace);
        using var select = Command(tx, """
            SELECT id,CASE WHEN octet_length(role)<=9 THEN role END,octet_length(content),
                is_error OR summary_for IS NOT NULL OR tool_call_id IS NOT NULL OR tool_name IS NOT NULL
                    OR EXISTS(SELECT 1 FROM interrupted_messages WHERE message_id=messages.id)
            FROM messages WHERE session_id=$id AND visible=1 ORDER BY id DESC LIMIT $limit
            """, ("id", id), ("limit", SideRowLimit + 1));
        using var row = select.ExecuteReader();
        var rows = new List<ChatMessage>();
        int seen = 0, remaining = SideTotalBytes;
        long last = 0;
        bool truncated = false;
        while (row.Read())
        {
            token.ThrowIfCancellationRequested();
            long sequence = row.GetInt64(0);
            if (seen == 0) last = sequence;
            if (++seen > SideRowLimit) { truncated = true; break; }
            if (row.GetBoolean(3) || Text(row, 1) is not ("user" or "assistant")) continue;
            long bytes = row.GetInt64(2);
            if (bytes == 0) continue;
            if (bytes > SideRowBytes) { truncated = true; continue; }
            if (bytes > remaining) { truncated = true; break; }
            remaining -= (int)bytes;

            // Read only a complete bounded UTF-8 field. A clipped prefix could conceal the
            // shape of a credential from the host's redactor. Count even discarded input.
            using var field = new SqliteBlob(tx.Connection!, "messages", "content", sequence, true);
            var buffer = new byte[(int)bytes];
            field.ReadExactly(buffer);
            string text;
            try { text = AttachedContext.Original(SideText.GetString(buffer)); }
            catch (DecoderFallbackException) { truncated = true; continue; }
            string role = row.GetString(1);
            if (role == "user") text = HumanPrompt.Text(text, false) ?? "";
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (text.Contains("--- Attached Context ---", StringComparison.Ordinal) ||
                Invisible().IsMatch(text) || text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            {
                truncated = true;
                continue;
            }
            rows.Add(new(role, text, Sequence: sequence));
        }
        rows.Reverse();
        return new SideQuestionSnapshot(this, session, route, rows.AsReadOnly(), last, truncated, SideRevision(tx, id));
    });

    private (SessionInfo Session, SessionRoute? Route) SideDestination(SqliteTransaction tx, string id,
        bool apiManaged, string? expectedWorkspace)
    {
        using var select = Command(tx, """
            SELECT s.id,s.title,s.workspace,s.model,s.created,s.updated,s.pinned,s.archived,s.parent,'',
                (SELECT COUNT(*) FROM messages WHERE session_id=s.id AND visible=1),s.input_tokens,s.output_tokens,
                a.session_id IS NOT NULL,r.destination,r.origin
            FROM sessions s LEFT JOIN session_routes r ON r.session_id=s.id
                LEFT JOIN api_managed a ON a.session_id=s.id
            WHERE s.id=$id AND s.profile=$profile AND (a.session_id IS NOT NULL)=$api
                AND octet_length(s.title)<=4096 AND COALESCE(octet_length(s.parent),0)<=256
                AND COALESCE(octet_length(s.workspace),0)<=32768 AND COALESCE(octet_length(s.model),0)<=4096
                AND COALESCE(octet_length(r.destination),0)<=4096 AND COALESCE(octet_length(r.origin),0)<=8192
            """, ("id", id), ("profile", Profile), ("api", apiManaged));
        using var row = select.ExecuteReader();
        if (!row.Read()) throw Missing();
        var session = Session(row);
        if ((apiManaged || expectedWorkspace != null) && session.Workspace != expectedWorkspace) throw Missing();
        return (session, row.IsDBNull(14) ? null : new(row.GetString(14), row.GetString(15)));
    }

    // Only the captured owner may count this request, once. A concurrent normal turn can
    // advance the transcript or change the model without changing which provider was billed.
    internal bool TryAddSideUsage(SideQuestionSnapshot snapshot, string model, long input, long output, long cached)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentOutOfRangeException.ThrowIfNegative(input);
        ArgumentOutOfRangeException.ThrowIfNegative(output);
        ArgumentOutOfRangeException.ThrowIfNegative(cached);
        if (!snapshot.Claim(this)) return false;
        return Write(tx =>
        {
            var session = snapshot.Session;
            using var update = Command(tx, """
                UPDATE sessions SET input_tokens=input_tokens+$input,output_tokens=output_tokens+$output
                WHERE id=$id AND profile=$profile AND workspace IS $workspace
                    AND EXISTS(SELECT 1 FROM api_managed WHERE session_id=$id)=$api
                """, ("id", session.Id), ("profile", Profile), ("workspace", session.Workspace),
                ("api", session.ApiManaged), ("input", input), ("output", output));
            if (update.ExecuteNonQuery() != 1) return false;
            RecordUsage(tx, session.Id, DateOnly.FromDateTime(DateTime.UtcNow), model, input, output, cached, 1);
            return true;
        });
    }
}
