using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

[assembly: InternalsVisibleTo("Hermes.History")]

namespace Hermes.Storage;

internal sealed record HistoryScope(string CurrentId, bool Users, bool Assistants, bool Tools,
    DateTimeOffset? After, DateTimeOffset? Before);
internal sealed record HistoryHeader(string Id, string Title, DateTimeOffset Created, DateTimeOffset Updated, string? Parent);
internal sealed record HistoryMessage(long Id, string Role, string? Content, DateTimeOffset Timestamp, bool Compacted);

public sealed partial class SessionStore
{
    // Keep discovery, hydration and lineage on one consistent profile snapshot.
    internal T ReadHistory<T>(HistoryScope scope, Func<HistoryReader, T> operation, CancellationToken token) => Read(tx =>
    {
        token.ThrowIfCancellationRequested();
        using var interrupted = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(_db.Handle!));
        var result = operation(new HistoryReader(tx, Profile, scope, token));
        token.ThrowIfCancellationRequested();
        return result;
    });

    internal sealed class HistoryReader(SqliteTransaction tx, string profile, HistoryScope scope, CancellationToken token)
    {
        private const string HeaderColumns = "s.id, s.title, s.created, s.updated, p.id";
        private const string Sessions = """
            sessions s LEFT JOIN sessions p ON p.id=s.parent AND p.profile=s.profile AND p.archived=0
            """;
        private const string Available = """
            s.profile=$profile AND s.archived=0 AND s.created>=$after AND s.created<$before
            """;
        private const string Visible = """
            m.visible=1 AND (s.id<>$current OR m.active=0)
            AND ((m.role='user' AND $users) OR (m.role='assistant' AND $assistants)
                OR (m.role='tool' AND $tools AND COALESCE(m.tool_name,'')<>'session_search'))
            AND m.content<>''
            AND m.content NOT LIKE '[CONTEXT COMPACTION%' AND m.content NOT LIKE '[CONTEXT SUMMARY%'
            AND (m.role<>'assistant' OR m.tool_calls IS NULL OR instr(m.tool_calls,'"session_search"')=0)
            """;
        // Never hydrate attachments, raw tool arguments, reasoning, workspace paths or drafts.
        // An oversized row must not be clipped before its sensitive values can be identified.
        private const string MessageColumns = """
            m.id, m.role, CASE WHEN length(CAST(m.content AS BLOB))<=131072 THEN m.content END, m.timestamp, m.active
            """;

        private SqliteCommand Select(string sql)
        {
            token.ThrowIfCancellationRequested();
            return Command(tx, sql, ("profile", profile), ("current", scope.CurrentId),
                ("users", scope.Users), ("assistants", scope.Assistants), ("tools", scope.Tools),
                ("after", scope.After?.UtcTicks ?? 0L), ("before", scope.Before?.UtcTicks ?? long.MaxValue));
        }

        private static HistoryHeader Header(SqliteDataReader row) =>
            new(row.GetString(0), row.GetString(1), Utc(row.GetInt64(2)), Utc(row.GetInt64(3)), Text(row, 4));

        private static HistoryMessage Message(SqliteDataReader row, int i = 0) =>
            new(row.GetInt64(i), row.GetString(i + 1), Text(row, i + 2), Utc(row.GetInt64(i + 3)), !row.GetBoolean(i + 4));

        internal HistoryHeader? Session(string id, bool ignoreTime = false)
        {
            using var cmd = Select($"""
                SELECT {HeaderColumns} FROM {Sessions}
                WHERE s.profile=$profile AND s.archived=0 AND s.id=$id
                    AND ($ignoreTime OR (s.created>=$after AND s.created<$before))
                """);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$ignoreTime", ignoreTime);
            using var row = cmd.ExecuteReader();
            return row.Read() ? Header(row) : null;
        }

        private static string LiteralFilter(SqliteCommand cmd, string column, string[][] groups)
        {
            var n = 0;
            string Term(string value)
            {
                var parameter = "$term" + n++;
                cmd.Parameters.AddWithValue(parameter, value);
                return $"contains_literal({column},{parameter})";
            }
            return string.Join(" OR ", groups.Select(group => "(" + string.Join(" AND ", group.Select(Term)) + ")"));
        }

        internal IEnumerable<HistoryHeader> SessionsByDate(string[][]? terms, bool oldest)
        {
            using var cmd = Select("");
            var filter = terms == null ? "1" : LiteralFilter(cmd, "s.title", terms);
            var order = oldest ? "s.created ASC" : terms == null ? "s.updated DESC" : "s.created DESC";
            cmd.CommandText = $"""
                SELECT {HeaderColumns} FROM {Sessions}
                WHERE {Available} AND s.id<>$current AND ({filter})
                    AND EXISTS (SELECT 1 FROM messages m WHERE m.session_id=s.id AND {Visible})
                ORDER BY {order}, s.id LIMIT 300
                """;
            using var row = cmd.ExecuteReader();
            while (row.Read())
            {
                token.ThrowIfCancellationRequested();
                yield return Header(row);
            }
        }

        internal IEnumerable<(HistoryHeader Session, HistoryMessage Message)> Matches(
            string[][] terms, string? sort, IReadOnlyList<string>? sessions)
        {
            using var cmd = Select("");
            var ids = "1";
            if (sessions != null)
            {
                if (sessions.Count == 0)
                    yield break;
                var names = sessions.Select((id, i) =>
                {
                    var name = "$sid" + i;
                    cmd.Parameters.AddWithValue(name, id);
                    return name;
                });
                ids = "s.id IN (" + string.Join(',', names) + ")";
            }

            // FTS only sees quoted literals. Shorter-than-trigram terms use an exact fallback.
            var indexed = terms.Select(group => group.Where(term => term.EnumerateRunes().Skip(2).Any()).ToArray()).ToArray();
            var useFts = indexed.All(group => group.Length != 0);
            var join = "";
            var filter = "";
            if (useFts)
            {
                static string Quote(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";
                var phrase = string.Join(" OR ", indexed.Select(group => "(" + string.Join(" AND ", group.Select(Quote)) + ")"));
                cmd.Parameters.AddWithValue("$phrase", phrase);
                join = "JOIN messages_fts ON messages_fts.rowid=m.id";
                filter = "messages_fts MATCH $phrase";
            }
            else
                filter = LiteralFilter(cmd, "m.content", terms);
            // Rank only IDs first. A repeated phrase in one busy chat must not consume
            // the entire discovery scan before a second conversation gets a single hit.
            var score = useFts && sort == null ? "messages_fts.rank" : "0";
            var order = sort == "oldest" ? "matched_at ASC, mid ASC" : "score, matched_at DESC, mid DESC";
            var priority = sessions == null ? $"ROW_NUMBER() OVER (PARTITION BY sid ORDER BY {order})" : "0";
            cmd.CommandText = $"""
                WITH hits AS MATERIALIZED (
                    SELECT m.id AS mid, m.timestamp AS matched_at, s.id AS sid, {score} AS score
                    FROM sessions s JOIN messages m ON m.session_id=s.id {join}
                    WHERE {Available} AND {Visible} AND {ids} AND ({filter})
                ), picked AS MATERIALIZED (
                    SELECT *, {priority} AS preferred FROM hits ORDER BY preferred, {order} LIMIT 300
                )
                SELECT {HeaderColumns}, {MessageColumns} FROM {Sessions}
                JOIN picked ON picked.sid=s.id JOIN messages m ON m.id=picked.mid
                ORDER BY preferred, {order}
                """;
            using var row = cmd.ExecuteReader();
            while (row.Read())
            {
                token.ThrowIfCancellationRequested();
                yield return (Header(row), Message(row, 5));
            }
        }

        internal int Count(string id, long? before = null)
        {
            using var cmd = Select($"""
                SELECT COUNT(*) FROM sessions s JOIN messages m ON s.id=m.session_id
                WHERE s.id=$id AND {Available} AND {Visible} AND m.id<$beforeId
                """);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$beforeId", before ?? long.MaxValue);
            return checked((int)(long)cmd.ExecuteScalar()!);
        }

        // A backward slice includes its pivot. The following forward slice starts after it.
        internal List<HistoryMessage> Slice(string id, int limit, bool reverse = false, long? pivot = null)
        {
            var compare = reverse ? "<=" : ">";
            var order = reverse ? "DESC" : "ASC";
            using var cmd = Select($"""
                SELECT {MessageColumns} FROM sessions s JOIN messages m ON s.id=m.session_id
                WHERE s.id=$id AND {Available} AND {Visible} AND m.id{compare}$pivot
                ORDER BY m.id {order} LIMIT $limit
                """);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$pivot", pivot ?? (reverse ? long.MaxValue : 0L));
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 41));
            using var row = cmd.ExecuteReader();
            var rows = new List<HistoryMessage>();
            while (row.Read())
            {
                token.ThrowIfCancellationRequested();
                rows.Add(Message(row));
            }
            if (reverse)
                rows.Reverse();
            return rows;
        }
    }
}
