using System.Text;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed record MessageMatch(long Sequence, string Snippet, string Role);

public sealed partial class SessionStore
{
    /// <summary>Newest first, one literal match per visible conversation row. Only the message body is searched.</summary>
    public IReadOnlyList<MessageMatch> FindMessages(string id, string query, int limit = 100, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Length > 256) throw new ArgumentOutOfRangeException(nameof(query), "Search for up to 256 characters.");
        if (limit is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(limit));
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query)) return [];
        return ReadTranscript<IReadOnlyList<MessageMatch>>(token, tx =>
        {
            using var select = Command(tx, $"""
                SELECT m.id, m.role, CASE WHEN octet_length(m.content)<=4096 THEN m.content END
                FROM messages m JOIN sessions s ON s.id=m.session_id
                WHERE s.profile=$profile AND m.session_id=$id AND m.visible=1{ConversationRoles}
                ORDER BY m.id DESC
                """, ("profile", Profile), ("id", id));
            using var row = select.ExecuteReader();
            var matches = new List<MessageMatch>();
            while (matches.Count < limit && row.Read())
            {
                token.ThrowIfCancellationRequested();
                long sequence = row.GetInt64(0);
                string? snippet = row.IsDBNull(2) ? SearchLargeBody(tx, sequence, query, token)
                    : MatchSnippet(row.GetString(2), query, false, false);
                if (snippet != null) matches.Add(new(sequence, snippet, row.GetString(1)));
            }
            return matches.AsReadOnly();
        });
    }

    private const int SnippetContext = 64;

    private static string? SearchLargeBody(SqliteTransaction tx, long sequence, string query, CancellationToken token)
    {
        // Keep enough overlap for both the literal and its surrounding text. The UTF-8 decoder
        // carries partial characters across reads, including supplementary-plane case pairs.
        using var field = new SqliteBlob(tx.Connection!, "messages", "content", sequence, true);
        var decoder = Encoding.UTF8.GetDecoder();
        Span<byte> bytes = stackalloc byte[8192];
        Span<char> text = stackalloc char[8192 + 512];
        int keep = 0;
        while (field.Position < field.Length)
        {
            token.ThrowIfCancellationRequested();
            int read = field.Read(bytes);
            if (read == 0) throw new EndOfStreamException("A saved message ended unexpectedly.");
            bool more = field.Position < field.Length;
            int length = keep + decoder.GetChars(bytes[..read], text[keep..], !more);
            string? found = MatchSnippet(text[..length], query, keep != 0, more);
            if (found != null) return found;
            keep = Math.Min(length, query.Length + 2 * SnippetContext + 2);
            text.Slice(length - keep, keep).CopyTo(text);
        }
        return null;
    }

    private static string? MatchSnippet(ReadOnlySpan<char> text, string query, bool earlier, bool later)
    {
        int position = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (position < 0) return null;
        int start = Math.Max(0, position - SnippetContext);
        int end = position + query.Length + SnippetContext;
        if (later && end >= text.Length) return null; // Finish this excerpt in the next overlapping window.
        end = Math.Min(text.Length, end);
        if (start > 0 && char.IsLowSurrogate(text[start])) start--;
        if (end < text.Length && char.IsLowSurrogate(text[end])) end++;
        return string.Concat(earlier || start > 0 ? "…" : "", text[start..end], later || end < text.Length ? "…" : "");
    }
}
