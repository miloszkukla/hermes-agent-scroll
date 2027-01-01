using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed record DailyUsage(DateOnly Day, TokenUsage Totals, long Requests);
public sealed record ModelUsage(string? Model, TokenUsage Totals, long Requests);
public sealed record SessionUsage(string Id, string Title, bool Archived, TokenUsage Totals, long Requests);

public sealed record UsageReport(
    TokenUsage Totals,
    TokenUsage Undated,
    long Requests,
    IReadOnlyList<DailyUsage> Daily,
    IReadOnlyList<ModelUsage> Models,
    IReadOnlyList<SessionUsage> Sessions)
{
    public int SessionCount => Sessions.Count;
    public long UnknownUsageRequests { get; init; }
    public IReadOnlyList<MixtureRouteUsage> MixtureRoutes { get; init; } = [];
    public IReadOnlyList<ServiceTierSummary> ServiceTiers { get; init; } = [];
}

public sealed partial class SessionStore
{
    private static void RecordUsage(SqliteTransaction tx, string id, DateOnly day, string? model, long input,
        long output, long cached, long requests)
    {
        using var insert = Command(tx, """
            INSERT INTO usage_by_day(session_id, day, model, input_tokens, output_tokens, cached_tokens, requests)
            VALUES($id, $day, $model, $input, $output, $cached, $requests)
            ON CONFLICT(session_id, day, model) DO UPDATE SET
                input_tokens=input_tokens+excluded.input_tokens,
                output_tokens=output_tokens+excluded.output_tokens,
                cached_tokens=cached_tokens+excluded.cached_tokens,
                requests=requests+excluded.requests
            """, ("id", id), ("day", day.DayNumber), ("model", model?.Trim() ?? ""),
            ("input", input), ("output", output), ("cached", cached), ("requests", requests));
        insert.ExecuteNonQuery();
    }

    /// <summary>
    /// Aggregate the current profile, including archived conversations, on inclusive UTC calendar dates.
    /// Undated historical totals are included only without date bounds. A null model denotes unknown attribution.
    /// </summary>
    public UsageReport Usage(DateOnly? from = null, DateOnly? through = null, bool countsOnly = false) =>
        Usage(from, through, countsOnly, null, null);

    private UsageReport Usage(DateOnly? from, DateOnly? through, bool countsOnly,
        SqliteTransaction? snapshot, string? sessionId)
    {
        if (from > through)
            throw new ArgumentException("The first date cannot be after the last date.", nameof(from));
        return snapshot == null ? Read(Calculate) : Calculate(snapshot);

        UsageReport Calculate(SqliteTransaction tx)
        {
            bool filtered = from.HasValue || through.HasValue;
            var total = new UsageCounter();
            var undated = new UsageCounter();
            var days = new Dictionary<DateOnly, UsageCounter>();
            var models = new Dictionary<string, UsageCounter>(StringComparer.Ordinal);
            var sessions = new List<SessionUsage>();
            using var query = Command(tx, """
                SELECT s.id, CASE WHEN $countsOnly OR $id IS NOT NULL THEN '' ELSE s.title END, s.archived, s.input_tokens, s.output_tokens,
                       u.day, CASE WHEN $countsOnly THEN '' ELSE u.model END,
                       u.input_tokens, u.output_tokens, u.cached_tokens, u.requests
                FROM sessions s LEFT JOIN usage_by_day u ON u.session_id=s.id
                WHERE s.profile=$profile AND ($id IS NULL OR s.id=$id) ORDER BY s.id
                """, ("profile", Profile), ("countsOnly", countsOnly), ("id", sessionId));
            using var row = query.ExecuteReader();
            bool more = row.Read();
            while (more)
            {
                string id = row.GetString(0);
                string title = row.GetString(1);
                bool archived = row.GetBoolean(2);
                long remainingInput = row.GetInt64(3), remainingOutput = row.GetInt64(4);
                var session = new UsageCounter();
                do
                {
                    if (!row.IsDBNull(5))
                    {
                        var day = DateOnly.FromDayNumber(row.GetInt32(5));
                        long input = row.GetInt64(7), output = row.GetInt64(8);
                        remainingInput = checked(remainingInput - input);
                        remainingOutput = checked(remainingOutput - output);
                        if (!(day < from || day > through))
                        {
                            long cached = row.GetInt64(9), requests = row.GetInt64(10);
                            session.Add(input, output, cached, requests);
                            if (sessionId == null) Bucket(days, day).Add(input, output, cached, requests);
                            if (!countsOnly) Bucket(models, row.GetString(6)).Add(input, output, cached, requests);
                        }
                    }
                    more = row.Read();
                } while (more && row.GetString(0) == id);

                // Old databases and upstream snapshots have only lifetime counters.
                // Neither the last activity date nor the current model describes when
                // those tokens were consumed. Never invent that historical detail.
                if (remainingInput < 0 || remainingOutput < 0)
                    throw new InvalidDataException("Dated usage exceeds the conversation's recorded token totals.");
                if (remainingInput != 0 || remainingOutput != 0)
                {
                    undated.Add(remainingInput, remainingOutput);
                    if (!filtered)
                    {
                        session.Add(remainingInput, remainingOutput);
                        if (!countsOnly) Bucket(models, "").Add(remainingInput, remainingOutput);
                    }
                }
                if (!filtered || session.Requests > 0)
                {
                    var usage = session.Totals;
                    total.Add(usage.InputTokens, usage.OutputTokens, usage.CachedTokens, session.Requests);
                    sessions.Add(new SessionUsage(id, title, archived, usage, session.Requests));
                }
            }

            var (unknown, routes) = MixtureUsage(tx, from, through, countsOnly || sessionId != null, sessionId);
            var (tierUnknown, tiers) = TierUsage(tx, from, through, countsOnly, sessionId);
            var codexUnknown = UnknownCodexUsage(tx, from, through, sessionId);
            return new UsageReport(total.Totals, undated.Totals, total.Requests,
                days.OrderByDescending(pair => pair.Key)
                    .Select(pair => new DailyUsage(pair.Key, pair.Value.Totals, pair.Value.Requests)).ToArray(),
                models.Select(pair => new ModelUsage(pair.Key.Length == 0 ? null : pair.Key, pair.Value.Totals, pair.Value.Requests))
                    .OrderByDescending(item => Combined(item.Totals)).ThenBy(item => item.Model, StringComparer.Ordinal).ToArray(),
                sessions.OrderByDescending(item => Combined(item.Totals)).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray())
                { UnknownUsageRequests = checked(unknown + tierUnknown + codexUnknown), MixtureRoutes = routes, ServiceTiers = tiers };
        }
    }

    private static decimal Combined(TokenUsage usage) => (decimal)usage.InputTokens + usage.OutputTokens;

    private static UsageCounter Bucket<TKey>(Dictionary<TKey, UsageCounter> groups, TKey key) where TKey : notnull
    {
        if (!groups.TryGetValue(key, out var value))
            groups.Add(key, value = new UsageCounter());
        return value;
    }

    private sealed class UsageCounter
    {
        private long _input, _output, _cached;
        internal long Requests { get; private set; }
        internal TokenUsage Totals => new(_input, _output, _cached);

        internal void Add(long input, long output, long cached = 0, long requests = 0)
        {
            checked
            {
                _input += input;
                _output += output;
                _cached += cached;
                Requests += requests;
            }
        }
    }
}
