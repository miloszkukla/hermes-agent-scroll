using System.Text;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    /// <summary>
    /// Literal, case-insensitive substring search. Quoting the entire FTS query
    /// keeps punctuation, paths, operators and pasted code out of the FTS parser.
    /// A one- or two-character search is shorter than a trigram.
    /// </summary>
    public IReadOnlyList<SearchHit> Search(string query, bool includeArchived = false, int limit = 100)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        query = query.Trim();
        if (query.Length == 0 || limit == 0)
            return [];

        return Read(tx =>
        {
            bool indexed = !query.Contains('\0') && query.EnumerateRunes().Skip(2).Any();
            string predicate = indexed
                ? "m.id IN (SELECT rowid FROM messages_fts WHERE messages_fts MATCH $phrase)"
                : """
                  m.session_id IN (SELECT id FROM sessions WHERE profile=$profile AND (archived=0 OR $includeArchived))
                  AND contains_literal(m.content, $query)
                  """;
            // Resolve FTS row IDs once, not once per conversation. Rank IDs
            // before loading large message bodies and counting transcript rows.
            using var command = Command(tx, $"""
                WITH matches AS MATERIALIZED (
                    SELECT m.id, m.session_id FROM messages m
                    WHERE m.visible=1 AND m.role NOT IN ('system','developer') AND {predicate}
                ), hits AS MATERIALIZED (
                    SELECT s.id AS session_id, m.id AS message_id
                    FROM sessions s LEFT JOIN matches m ON m.session_id=s.id
                    WHERE s.profile=$profile AND (s.archived=0 OR $includeArchived)
                        AND (m.id IS NOT NULL OR contains_literal(s.title,$query))
                    ORDER BY s.updated DESC, s.id, m.id DESC LIMIT $limit
                )
                SELECT {SessionColumns}, m.id, COALESCE(m.content,s.title)
                FROM hits JOIN sessions s ON s.id=hits.session_id
                LEFT JOIN messages m ON m.id=hits.message_id
                ORDER BY s.updated DESC, s.id, m.id DESC
                """, ("query", query), ("profile", Profile), ("includeArchived", includeArchived), ("limit", limit));
            if (indexed)
                command.Parameters.AddWithValue("$phrase", "\"" + query.Replace("\"", "\"\"") + "\"");
            using var row = command.ExecuteReader();
            var hits = new List<SearchHit>();
            while (row.Read())
                hits.Add(new SearchHit(Session(row), row.IsDBNull(14) ? null : row.GetInt64(14), Snippet(row.GetString(15), query)));
            return hits;
        });
    }

    private static string Snippet(string text, string query)
    {
        int position = Math.Max(0, text.IndexOf(query, StringComparison.OrdinalIgnoreCase));
        int start = Math.Max(0, position - 65);
        int end = Math.Min(text.Length, start + 180);
        if (start > 0 && char.IsLowSurrogate(text[start]))
            start--;
        if (end < text.Length && char.IsLowSurrogate(text[end]))
            end++;
        string preview = Whitespace().Replace(text[start..end], " ").Trim();
        return (start > 0 ? "…" : "") + preview + (end < text.Length ? "…" : "");
    }
}
