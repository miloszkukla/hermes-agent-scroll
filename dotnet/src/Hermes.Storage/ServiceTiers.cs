using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed record ServiceTierSummary(string Model, string RequestedTier, string? ReportedTier,
    TokenUsage Totals, long Requests, long UnknownUsageRequests)
{
    public bool HasOrdinaryRate => Ordinary(RequestedTier, ReportedTier);
    internal static bool Ordinary(string requested, string? reported) =>
        requested == "normal" && reported is "normal" or "default" or "standard";

    // A dropped stream can report a partial counter. Keep those tokens, but do not
    // use them to price the request or disqualify completed calls in the same group.
    internal TokenUsage? PartialTotals { get; init; }
    public TokenUsage Unpriced => !HasOrdinaryRate ? Totals :
        UnknownUsageRequests == 0 ? new(0, 0) : PartialTotals ?? Totals;
}

public sealed partial class SessionStore
{
    internal bool HasFastHistory(string id) => Read(tx =>
    {
        using var select = Command(tx, """
            SELECT EXISTS(SELECT 1 FROM messages WHERE session_id=$id AND visible=1
                AND role IN ('user','assistant','tool'))
            FROM sessions WHERE id=$id AND profile=$profile
                AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=$id)
            """, ("id", id), ("profile", Profile));
        return select.ExecuteScalar() is long present ? present != 0 : throw Missing();
    });

    // This is a subset of usage_by_day, never a second charge. An empty reported
    // value represents a missing field, distinct from an unrecognized provider tier.
    private static void ServiceTierSchema(SqliteTransaction tx)
    {
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS usage_service_tiers (
                session_id TEXT NOT NULL,
                day INTEGER NOT NULL CHECK(day BETWEEN 0 AND 3652058),
                model TEXT NOT NULL CHECK(length(model) BETWEEN 1 AND 4096),
                requested TEXT NOT NULL CHECK(requested IN ('normal','priority','fast','ultrafast')),
                reported TEXT NOT NULL CHECK(reported IN ('','unknown','normal','default','standard',
                    'priority','fast','ultrafast','flex','auto','batch','scale')),
                incomplete INTEGER NOT NULL CHECK(incomplete IN (0,1)),
                input_tokens INTEGER NOT NULL CHECK(input_tokens>=0),
                output_tokens INTEGER NOT NULL CHECK(output_tokens>=0),
                cached_tokens INTEGER NOT NULL CHECK(cached_tokens>=0),
                requests INTEGER NOT NULL CHECK(requests>0),
                PRIMARY KEY(session_id,day,model,requested,reported,incomplete),
                FOREIGN KEY(session_id,day,model) REFERENCES usage_by_day(session_id,day,model) ON DELETE CASCADE
            ) STRICT, WITHOUT ROWID;
            """);
        schema.ExecuteNonQuery();
    }

    public void AddTierUsage(string sessionId, string model, TokenUsage usage) =>
        AddTierUsage(sessionId, model, usage, DateTimeOffset.UtcNow);

    public void AddTierUsage(string sessionId, string model, TokenUsage usage, DateTimeOffset timestamp)
    {
        ArgumentNullException.ThrowIfNull(usage);
        if (!ValidTier(model, usage.Tier))
            throw new ArgumentException("Supply an exact model ID and recognized service tier.");
        var day = DateOnly.FromDateTime(timestamp.UtcDateTime);
        Write(tx =>
        {
            RecordSessionUsage(tx, sessionId, usage.InputTokens, usage.OutputTokens, model, usage.CachedTokens, day);
            RecordTier(tx, sessionId, day, model, usage, 1);
        });
    }

    private static bool ValidTier(string? model, ServiceTierUsage? tier) =>
        model is { Length: > 0 and <= 4096 } && model.Trim() == model && !model.Any(char.IsControl) &&
        tier is { Requested: "normal" or "priority" or "fast" or "ultrafast",
            Reported: null or "unknown" or "normal" or "default" or "standard" or "priority" or "fast" or
                "ultrafast" or "flex" or "auto" or "batch" or "scale" };

    private static void RecordTier(SqliteTransaction tx, string id, DateOnly day, string model, TokenUsage usage, long requests)
    {
        var tier = usage.Tier!;
        using var insert = Command(tx, """
            INSERT INTO usage_service_tiers
            VALUES($id,$day,$model,$requested,$reported,$incomplete,$input,$output,$cached,$requests)
            ON CONFLICT(session_id,day,model,requested,reported,incomplete) DO UPDATE SET
                input_tokens=input_tokens+excluded.input_tokens,
                output_tokens=output_tokens+excluded.output_tokens,
                cached_tokens=cached_tokens+excluded.cached_tokens,
                requests=requests+excluded.requests
            """, ("id", id), ("day", day.DayNumber), ("model", model), ("requested", tier.Requested),
            ("reported", tier.Reported ?? ""), ("incomplete", tier.UnknownUsage), ("input", usage.InputTokens),
            ("output", usage.OutputTokens), ("cached", usage.CachedTokens), ("requests", requests));
        insert.ExecuteNonQuery();
    }

    public IReadOnlyList<ServiceTierSummary> ServiceTiers(string id) => Read(tx =>
    {
        using var select = Command(tx, """
            SELECT 1 FROM sessions WHERE id=$id AND profile=$profile
                AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=$id)
            """, ("id", id), ("profile", Profile));
        if (select.ExecuteScalar() == null) throw Missing();
        return TierUsage(tx, null, null, false, id).Tiers;
    });

    private (long Unknown, IReadOnlyList<ServiceTierSummary> Tiers) TierUsage(SqliteTransaction tx,
        DateOnly? from, DateOnly? through, bool countsOnly, string? sessionId = null)
    {
        using var select = Command(tx, """
            SELECT CASE WHEN $counts THEN '' ELSE t.model END,
                CASE WHEN $counts THEN '' ELSE requested END,
                CASE WHEN $counts THEN '' ELSE reported END,
                sum(input_tokens),sum(output_tokens),sum(cached_tokens),sum(requests),
                sum(incomplete*requests),sum(incomplete*input_tokens),
                sum(incomplete*output_tokens),sum(incomplete*cached_tokens)
            FROM usage_service_tiers t
            WHERE session_id IN (SELECT id FROM sessions WHERE profile=$profile AND ($id IS NULL OR id=$id))
                AND day BETWEEN $from AND $through
            GROUP BY 1,2,3 ORDER BY 1,2,3
            """, ("counts", countsOnly), ("profile", Profile), ("id", sessionId),
            ("from", from?.DayNumber ?? 0), ("through", through?.DayNumber ?? DateOnly.MaxValue.DayNumber));
        using var row = select.ExecuteReader();
        var tiers = new List<ServiceTierSummary>();
        long unknown = 0;
        while (row.Read())
        {
            long incomplete = row.GetInt64(7);
            unknown = checked(unknown + incomplete);
            if (countsOnly) continue;
            string requested = row.GetString(1), reported = row.GetString(2);
            long requests = row.GetInt64(6);
            bool mixed = incomplete > 0 && incomplete < requests && ServiceTierSummary.Ordinary(requested, reported);
            tiers.Add(new(row.GetString(0), requested, reported.Length == 0 ? null : reported,
                new(row.GetInt64(3), row.GetInt64(4), row.GetInt64(5)), requests, incomplete)
            {
                PartialTotals = mixed ? new(row.GetInt64(8), row.GetInt64(9), row.GetInt64(10)) : null
            });
        }
        return (unknown, tiers.AsReadOnly());
    }

    internal static void ValidateServiceTiers(SqliteTransaction tx)
    {
        using var check = Command(tx, """
            SELECT 1 FROM usage_service_tiers t LEFT JOIN usage_by_day u USING(session_id,day,model)
            GROUP BY t.session_id,t.day,t.model
            HAVING u.requests IS NULL OR sum(t.requests)>u.requests OR sum(t.input_tokens)>u.input_tokens
                OR sum(t.output_tokens)>u.output_tokens OR sum(t.cached_tokens)>u.cached_tokens
                OR (sum(t.requests)=u.requests AND (sum(t.input_tokens)<>u.input_tokens
                    OR sum(t.output_tokens)<>u.output_tokens OR sum(t.cached_tokens)<>u.cached_tokens))
            LIMIT 1
            """);
        if (check.ExecuteScalar() != null)
            throw new InvalidDataException("Service tier usage exceeds the recorded daily totals.");
    }
}
