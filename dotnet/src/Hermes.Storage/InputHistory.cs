using Hermes.Context;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed record InputSource(LiveBoundary Boundary, long Sequence, string Original, string Draft);

public sealed partial class SessionStore
{
    // Page by physical ID, independently of the visible transcript window. Do not select
    // attachments, hidden rows, oversized bodies, machine handoffs or reviewed mixtures.
    internal (LiveBoundary Boundary, List<(long Sequence, string Text)> Inputs) InputHistory(
        string id, long beforeOrAfter, bool newer) => Read(tx =>
    {
        var boundary = ReadLiveBoundary(tx, id) ?? throw Missing();
        if (boundary.Queued || boundary.Automatic)
            throw new InvalidOperationException("Finish pending work before browsing input history.");
        string comparison = newer ? ">" : "<";
        string order = newer ? "ASC" : "DESC";
        using var select = Command(tx, $"""
            WITH nearby AS MATERIALIZED (
                SELECT id FROM messages WHERE session_id=$id AND visible=1 AND id {comparison} $cursor
                ORDER BY id {order} LIMIT 512
            )
            SELECT m.id, m.content FROM nearby JOIN messages m ON m.id=nearby.id
            WHERE m.role='user' AND m.summary_for IS NULL AND m.is_error=0
                AND m.tool_name IS NULL AND m.tool_call_id IS NULL AND COALESCE(m.tool_calls,'[]')='[]'
                AND octet_length(m.content) BETWEEN 1 AND 16384
                AND NOT EXISTS(SELECT 1 FROM mixture_prompts WHERE message_id=m.id)
            ORDER BY m.id {order} LIMIT 64
            """, ("id", id), ("cursor", beforeOrAfter == 0 && !newer ? long.MaxValue : beforeOrAfter));
        using var rows = select.ExecuteReader();
        var inputs = new List<(long, string)>();
        while (rows.Read())
        {
            string body = rows.GetString(1);
            if (!ReferenceEquals(body, HumanPrompt.Text(body, false)) || AttachedContext.IsExpanded(body) ||
                body.AsSpan().TrimStart().StartsWith('/') || !CompactionRecovery.Genuine(body)) continue;
            inputs.Add((rows.GetInt64(0), body));
            if (inputs.Count == 16) break;
        }
        return (boundary, inputs);
    });

    private void CheckInputSource(SqliteTransaction tx, string id, InputSource source)
    {
        using var select = Command(tx, """
            SELECT 1 FROM messages m JOIN sessions s ON s.id=m.session_id
            WHERE s.id=$id AND s.profile=$profile AND s.draft=$draft AND m.id=$sequence
                AND m.visible=1 AND m.role='user' AND m.summary_for IS NULL AND m.content=$body
                AND NOT EXISTS(SELECT 1 FROM mixture_prompts WHERE message_id=m.id)
            """, ("id", id), ("profile", Profile), ("draft", source.Draft),
            ("sequence", source.Sequence), ("body", source.Original));
        if (select.ExecuteScalar() == null)
            throw new InvalidOperationException("The saved draft or message changed. Return to your draft before sending.");
    }
}
