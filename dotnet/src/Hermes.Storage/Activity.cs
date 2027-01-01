using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed record ActivityCount(string Name, long Count);
public sealed record DailyActivity(DateOnly Day, long Count);

public sealed record ActivityReport(
    long Messages,
    long UserMessages,
    long AssistantMessages,
    long ToolCalls,
    long ToolErrors,
    long Sessions,
    IReadOnlyList<ActivityCount> Tools,
    IReadOnlyList<ActivityCount> Skills,
    IReadOnlyList<ActivityCount> Roles,
    IReadOnlyList<long> Hours,
    IReadOnlyList<DailyActivity> Daily);

public sealed partial class SessionStore
{
    /// <summary>
    /// Count saved, visible messages in inclusive UTC dates. Archived conversations and the original rows behind
    /// summaries are included. Copied branch history is counted per transcript. Tool calls measure requests.
    /// </summary>
    public ActivityReport Activity(DateOnly? from = null, DateOnly? through = null, CancellationToken token = default,
        bool countsOnly = false)
    {
        if (from > through)
            throw new ArgumentException("The first date cannot be after the last date.", nameof(from));
        token.ThrowIfCancellationRequested();
        try { return Read(Measure); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 9 && token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }

        ActivityReport Measure(SqliteTransaction tx)
        {
            using var interrupted = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(_db.Handle!));
            var roles = new Dictionary<string, long>(StringComparer.Ordinal);
            var tools = new Dictionary<string, long>(StringComparer.Ordinal);
            var skills = new Dictionary<string, long>(StringComparer.Ordinal);
            var days = new Dictionary<DateOnly, long>();
            var hours = new long[24];
            long messages = 0, sessions = 0, calls = 0, errors = 0;
            long? previous = null;
            long start = (from ?? DateOnly.MinValue).DayNumber * TimeSpan.TicksPerDay;
            long end = ((through ?? DateOnly.MaxValue).DayNumber + 1L) * TimeSpan.TicksPerDay;
            const string filter = "s.profile=$profile AND m.visible=1 AND m.timestamp>=$start AND m.timestamp<$end";
            SqliteCommand Select(string sql) => Command(tx, sql, ("profile", Profile), ("start", start), ("end", end));

            // Never project message bodies, reasoning, attachments, titles, workspace paths or raw arguments.
            using (var query = Select($"""
                SELECT s.rowid, m.timestamp, m.is_error,
                       CASE WHEN m.role IN ('user','assistant','system','developer','tool') THEN m.role ELSE 'other' END,
                       CASE WHEN m.role='assistant' AND json_valid(m.tool_calls) THEN json_array_length(m.tool_calls) ELSE 0 END
                FROM sessions s JOIN messages m ON m.session_id=s.id
                WHERE {filter} ORDER BY s.rowid
                """))
            using (var rows = query.ExecuteReader())
            {
                while (rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    long owner = rows.GetInt64(0);
                    if (owner != previous) sessions++;
                    previous = owner;
                    long ticks = rows.GetInt64(1);
                    var day = DateOnly.FromDayNumber((int)(ticks / TimeSpan.TicksPerDay));
                    string role = rows.GetString(3);
                    days[day] = days.GetValueOrDefault(day) + 1;
                    hours[ticks / TimeSpan.TicksPerHour % 24]++;
                    roles[role] = roles.GetValueOrDefault(role) + 1;
                    if (role == "tool" && rows.GetBoolean(2)) errors++;
                    calls += rows.GetInt64(4);
                    messages++;
                }
            }

            if (calls > 0 && !countsOnly)
            {
                using var details = Select($"""
                    WITH calls(name, args) AS (
                        SELECT json_extract(j.value,'$.Name'), json_extract(j.value,'$.Arguments')
                        FROM sessions s JOIN messages m ON m.session_id=s.id
                        CROSS JOIN json_each(CASE WHEN json_valid(m.tool_calls) THEN m.tool_calls ELSE '[]' END) j
                        WHERE {filter} AND m.role='assistant' AND j.type='object' AND typeof(j.key)='integer'
                    )
                    SELECT substr(name,1,129),
                           CASE WHEN name='skill_view' AND json_valid(args) THEN substr(json_extract(args,'$.name'),1,65) END
                    FROM calls
                    """);
                using var rows = details.ExecuteReader();
                while (rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    Count(tools, Text(rows, 0), 128);
                    if (!rows.IsDBNull(1)) Count(skills, rows.GetString(1), 64);
                }
            }
            token.ThrowIfCancellationRequested();
            return new(messages, roles.GetValueOrDefault("user"), roles.GetValueOrDefault("assistant"), calls, errors,
                sessions, Ranked(tools), Ranked(skills), Ranked(roles), hours,
                days.OrderByDescending(row => row.Key).Select(row => new DailyActivity(row.Key, row.Value)).ToArray());
        }

        static void Count(Dictionary<string, long> totals, string? name, int maximum)
        {
            if (name == null || name.Length == 0 || name.Length > maximum ||
                !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ||
                totals.Count >= 1024 && !totals.ContainsKey(name))
                name = "other";
            totals[name] = totals.GetValueOrDefault(name) + 1;
        }

        static ActivityCount[] Ranked(Dictionary<string, long> counts) =>
            counts.OrderByDescending(row => row.Value).ThenBy(row => row.Key, StringComparer.Ordinal)
                .Select(row => new ActivityCount(row.Key, row.Value)).ToArray();
    }
}
