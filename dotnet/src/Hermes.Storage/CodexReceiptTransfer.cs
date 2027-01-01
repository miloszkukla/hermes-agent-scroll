using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    // Transfers carry the unconfirmed subset of each day's ordinary usage.
    // They never carry the dispatch ticket or the user-message sequence.
    private static void CheckUnknownCodex(string? model, long unknown, long requests, long input, long output, long cached)
    {
        if (model == null || !model.StartsWith(CodexPrefix, StringComparison.Ordinal) ||
            !ValidCodexId(model[CodexPrefix.Length..]) || unknown <= 0 || unknown > requests ||
            input < 0 || output < 0 || cached < 0 ||
            unknown == requests && (input != 0 || output != 0 || cached != 0))
            throw new InvalidDataException("Invalid Codex request counts or inconsistent daily usage.");
    }

    internal static void ValidateCodexUsage(SqliteTransaction tx)
    {
        // A label can also be used by a mixture or a tiered provider. Their
        // requests are disjoint from the outstanding Codex reservations.
        using var select = Command(tx, """
            WITH attributed AS (
                SELECT t.session_id,t.day,t.model,t.requests,t.input_tokens,t.output_tokens,t.cached_tokens
                FROM usage_service_tiers t JOIN usage_codex_unknown c USING(session_id,day,model)
                UNION ALL
                SELECT r.session_id,c.day,q.model,1,q.input,q.output,q.cached
                FROM mixture_requests q JOIN mixture_runs r ON r.id=q.run_id
                JOIN usage_codex_unknown c ON c.session_id=r.session_id AND c.model=q.model AND c.day=q.started/$ticks
            )
            SELECT c.model,c.requests,u.requests-COALESCE(sum(t.requests),0),
                u.input_tokens-COALESCE(sum(t.input_tokens),0),u.output_tokens-COALESCE(sum(t.output_tokens),0),
                u.cached_tokens-COALESCE(sum(t.cached_tokens),0)
            FROM usage_codex_unknown c LEFT JOIN usage_by_day u USING(session_id,day,model)
            LEFT JOIN attributed t USING(session_id,day,model)
            GROUP BY c.session_id,c.day,c.model
            """, ("ticks", TimeSpan.TicksPerDay));
        using var rows = select.ExecuteReader();
        while (rows.Read())
        {
            if (rows.IsDBNull(2)) throw new InvalidDataException("Codex usage has no matching daily entry.");
            CheckUnknownCodex(rows.GetString(0), rows.GetInt64(1), rows.GetInt64(2),
                rows.GetInt64(3), rows.GetInt64(4), rows.GetInt64(5));
        }
    }
}
