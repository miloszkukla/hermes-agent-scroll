using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Hermes.Storage;

namespace Hermes.History;

internal sealed class HistoryError(string message) : Exception(message);

internal sealed record SearchRequest(HistoryScope Scope, string? SessionId, long? Anchor, int Window, SearchTerms? Terms,
    int Limit, string? Sort, bool Full, string[] Excluded, bool IncludeLineage, bool Summarize)
{
    private sealed record Arguments(string? Query = null, string? SessionId = null, long? AroundMessageId = null,
        int Window = 5, int? Limit = null, string? RoleFilter = null, string? Sort = null, string? Detail = null,
        string? After = null, string? Before = null, string[]? ExcludeSessionIds = null, string? Profile = null,
        bool IncludeLineage = false, bool Summarize = false);

    private static readonly JsonSerializerOptions Input = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 5
    };
    private static readonly Regex Duration = new(@"^([0-9]{1,8})\s*([hdw])$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly string[] Formats =
    [
        "yyyy-MM-dd", "yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
        "yyyy-MM-dd HH:mmK", "yyyy-MM-dd HH:mm:ssK", "yyyy-MM-dd HH:mm:ss.FFFFFFFK"
    ];

    private static DateTimeOffset? Bound(string? raw, DateTimeOffset now)
    {
        raw = raw?.Trim();
        if (string.IsNullOrEmpty(raw)) return null;
        if (raw.Length <= 40)
        {
            var match = Duration.Match(raw);
            if (match.Success)
            {
                var amount = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                var hours = amount * (match.Groups[2].Value.ToLowerInvariant() switch { "h" => 1, "d" => 24, _ => 168 });
                if (hours <= now.UtcTicks / TimeSpan.TicksPerHour)
                    return now.AddHours(-hours);
            }
            if (DateTimeOffset.TryParseExact(raw, Formats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var bound))
                return bound;
        }
        throw new HistoryError("Use an ISO date, timestamp or relative duration such as 24h, 7d or 2w.");
    }

    private static string ResolveId(string? value, string profile)
    {
        var id = value?.Trim() ?? "";
        if (id.StartsWith("@session:", StringComparison.Ordinal))
        {
            id = id[9..];
            var slash = id.IndexOf('/');
            if (slash >= 0)
            {
                if (id[..slash] != profile)
                    throw new HistoryError("Session links must refer to the current profile.");
                id = id[(slash + 1)..];
            }
        }
        return Guid.TryParseExact(id, "N", out var guid)
            ? guid.ToString("N") : throw new HistoryError("Use a session_id or link returned by session_search.");
    }

    internal static SearchRequest Parse(JsonElement input, string profile, string current, DateTimeOffset now)
    {
        if (input.ValueKind != JsonValueKind.Object || input.GetRawText().Length > 16_384)
            throw new HistoryError("Use a small JSON object with the documented search fields.");
        var args = input.Deserialize<Arguments>(Input) ?? throw new JsonException();
        if (args.Profile != null && args.Profile != profile)
            throw new HistoryError("Only conversations in the current profile are available.");
        var id = string.IsNullOrWhiteSpace(args.SessionId) ? null : ResolveId(args.SessionId, profile);
        if (args.AroundMessageId is <= 0 || args.AroundMessageId != null && id == null)
            throw new HistoryError("A positive around_message_id requires its owning session_id.");
        var query = args.AroundMessageId == null ? args.Query?.Trim() : null;
        var terms = string.IsNullOrEmpty(query) ? null : SearchTerms.Parse(query);
        if (args.Summarize && id == null && terms == null)
            throw new HistoryError("Select a session_id or query before requesting a summary.");
        if (args.IncludeLineage && (id == null || terms == null))
            throw new HistoryError("Use include_lineage with session_id and query to search this conversation and its ancestors.");
        var roles = (args.RoleFilter ?? "user,assistant").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (roles.Length == 0 || roles.Any(role => role is not ("user" or "assistant" or "tool")))
            throw new HistoryError("role_filter accepts user, assistant and tool.");
        var after = Bound(args.After, now);
        var before = Bound(args.Before, now);
        if (after >= before)
            throw new HistoryError("The after bound must be earlier than before.");
        if (args.Sort is not (null or "newest" or "oldest") || args.Detail is not (null or "adaptive" or "full"))
            throw new HistoryError("Choose newest or oldest for sort, and adaptive or full for detail.");
        if (args.ExcludeSessionIds is { Length: > 20 })
            throw new HistoryError("Exclude at most 20 sessions per search.");
        var excluded = args.ExcludeSessionIds?.Select(value => ResolveId(value, profile)).Distinct().ToArray() ?? [];
        if (excluded.Length != 0 && id != null)
            throw new HistoryError("Use exclude_session_ids when browsing or discovering sessions.");
        var scope = new HistoryScope(current, roles.Contains("user"), roles.Contains("assistant"), roles.Contains("tool"), after, before);
        return new(scope, id, args.AroundMessageId, Math.Clamp(args.Window, 1, 20), terms,
            Math.Clamp(args.Limit ?? (terms == null ? 10 : 3), 1, 10), args.Sort, args.Detail == "full", excluded,
            args.IncludeLineage, args.Summarize);
    }
}
