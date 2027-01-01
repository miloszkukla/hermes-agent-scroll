using System.Text.Json;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    private static Dictionary<(int Day, string Model), List<object>> ExportTiers(SqliteTransaction tx, string id)
    {
        using var select = Command(tx, """
            SELECT day,model,requested,reported,incomplete,input_tokens,output_tokens,cached_tokens,requests
            FROM usage_service_tiers WHERE session_id=$id ORDER BY day,model,requested,reported,incomplete
            """, ("id", id));
        using var row = select.ExecuteReader();
        var result = new Dictionary<(int, string), List<object>>();
        while (row.Read())
        {
            var key = (row.GetInt32(0), row.GetString(1));
            if (!result.TryGetValue(key, out var group)) result.Add(key, group = []);
            var reported = row.GetString(3);
            group.Add(new
            {
                requested = row.GetString(2),
                reported = reported.Length == 0 ? null : reported,
                unknown_usage = row.GetBoolean(4),
                input_tokens = row.GetInt64(5),
                output_tokens = row.GetInt64(6),
                cached_tokens = row.GetInt64(7),
                requests = row.GetInt64(8)
            });
        }
        return result;
    }

    private static void ImportTiers(SqliteTransaction tx, string id, DateOnly day, string? model,
        JsonElement tiers, long input, long output, long cached, long requests)
    {
        static InvalidDataException Invalid() => new("Invalid service tier details or inconsistent daily totals.");
        if (tiers.ValueKind != JsonValueKind.Array || tiers.GetArrayLength() is 0 or > 128) throw Invalid();
        var seen = new HashSet<ServiceTierUsage>();
        foreach (var item in tiers.EnumerateArray())
        {
            long Take(string name, ref long remaining)
            {
                var field = Field(item, name);
                if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt64(out long value) ||
                    value < 0 || value > remaining) throw Invalid();
                remaining -= value;
                return value;
            }

            var incomplete = Field(item, "unknown_usage");
            if (incomplete.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                Field(item, "reported").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String))
                throw Invalid();
            var tier = new ServiceTierUsage(String(item, "requested") ?? "", String(item, "reported"), incomplete.GetBoolean());
            if (!ValidTier(model, tier) || !seen.Add(tier)) throw Invalid();
            long count = Take("requests", ref requests);
            if (count == 0) throw Invalid();
            var usage = new TokenUsage(Take("input_tokens", ref input), Take("output_tokens", ref output),
                Take("cached_tokens", ref cached)) { Tier = tier };
            RecordTier(tx, id, day, model!, usage, count);
        }
        if (requests == 0 && (input != 0 || output != 0 || cached != 0)) throw Invalid();
    }
}
