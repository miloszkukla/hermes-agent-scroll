using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hermes.Context;
using Hermes.Tools;

namespace Hermes.Starmap;

/// <summary>Read-only projection of a single profile. Building the graph never calls a model or opens a transcript.</summary>
public static partial class LearningGraph
{
    public const int MaxNodes = 512;
    public const int MaxEdges = 2048;
    public const int MaxMemoryCards = 128;
    private static readonly string[] DateFields =
        ["last_activity_at", "last_used_at", "last_viewed_at", "last_patched_at", "created_at"];

    private sealed record Activity(string Name, int Uses, string? Creator, bool Pinned, string State,
        string? Source, long? Timestamp, string DateSource);

    private sealed record Skill(StarmapNode Node, IReadOnlyList<string> Related);

    public static StarmapGraph Build(string profileHome, bool includeMemory = false,
        IEnumerable<string>? secrets = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var profile = new FileAccessPolicy(profileHome);
        var known = secrets?.Where(value => !string.IsNullOrEmpty(value)).Distinct().ToArray() ?? [];
        var cards = new List<StarmapMemoryCard>();
        var candidates = new List<Skill>();
        var truncated = false;
        try
        {
            FileAccessPolicy.RejectLinkedAncestors(profile.Root);
            if (includeMemory)
                ReadCards(profile, cards, known, ref truncated, cancellationToken);
            ReadSkills(profile, candidates, known, ref truncated, cancellationToken);
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            truncated = true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var skills = candidates.OrderByDescending(s => s.Node.Timestamp)
            .ThenBy(s => s.Node.Id, StringComparer.Ordinal).Take(MaxNodes - cards.Count).ToArray();
        truncated |= candidates.Count > skills.Length;
        var nodes = skills.Select(s => s.Node).ToList();
        var counts = nodes.GroupBy(node => node.Category).Select(group => new StarmapCluster(group.Key, group.Count()))
            .OrderByDescending(cluster => cluster.Count).ThenBy(cluster => cluster.Category, StringComparer.Ordinal).ToArray();
        foreach (var card in cards)
            nodes.Add(new(card.Id, card.Title, "memory", "memory", card.Timestamp, 0, "active", "memory",
                false, card.Source, "file_modified", card.Source));
        var clusters = nodes.GroupBy(node => node.Category).Select(group => new StarmapCluster(group.Key, group.Count()))
            .OrderByDescending(cluster => cluster.Count).ThenBy(cluster => cluster.Category, StringComparer.Ordinal).ToArray();

        var memoryEdges = MemoryEdges(skills, cards, cancellationToken);
        var edges = RelatedEdges(skills, MaxEdges - memoryEdges.Count, ref truncated, cancellationToken);
        var linked = edges.SelectMany(edge => new[] { edge.Source, edge.Target }).Distinct().Count();
        var n = skills.Length;
        var stats = new StarmapStats(n, edges.Count, cards.Count, memoryEdges.Count,
            skills.Count(s => s.Node.UseCount > 0), skills.Count(s => s.Node.CreatedBy == "agent"),
            counts.Length, linked, truncated, n == 0 ? 0 : Math.Round((double)edges.Count / n, 3),
            n == 0 ? 0 : Math.Round(100.0 * (n - linked) / n, 1))
        {
            TopCategories = counts.Take(8).ToArray()
        };
        edges.AddRange(memoryEdges);
        return new(nodes.AsReadOnly(), edges.AsReadOnly(), clusters, cards.AsReadOnly(), stats);
    }

    private static bool Unavailable(Exception error) => error is IOException or ArgumentException or
        UnauthorizedAccessException or InvalidDataException or JsonException;

    private static bool SafeLabel(string name, string[] known) =>
        name.Length is > 0 and <= 64 && name.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or ' ') &&
        SecretRedactor.Redact(name, known) == name;

    private static void ReadSkills(FileAccessPolicy profile, List<Skill> output, string[] known, ref bool truncated,
        CancellationToken token)
    {
        var activity = new List<Activity>();
        foreach (var (name, value) in SkillUsage.Load(profile))
        {
            token.ThrowIfCancellationRequested();
            if (value is not JsonObject record || !SafeLabel(name, known)) continue;
            var creator = Text(record["created_by"]) switch
            {
                "agent" => "agent", "learn" => "learn", "hub" => "hub", "import" => "import",
                _ => Flag(record["agent_created"]) ? "agent" : null
            };
            var uses = SkillUsage.Count(record["use_count"]);
            if (creator is not ("agent" or "learn") && uses == 0) continue;
            var state = Text(record["state"]);
            var source = Text(record["source"]);
            if (state == "archived" || source == "external") continue;
            var (timestamp, dateSource) = ActivityDate(record);
            activity.Add(new(name, uses, creator, Flag(record["pinned"]), state == "stale" ? "stale" : "active",
                source, timestamp, dateSource));
        }

        // Bound lookup work even for a profile with many expired records pointing at missing skills.
        var selected = activity.OrderByDescending(a => a.Timestamp).ThenBy(a => a.Name, StringComparer.Ordinal)
            .Take(MaxNodes * 2).ToDictionary(a => a.Name, StringComparer.Ordinal);
        var catalog = new SkillCatalog(profile.Root);
        var skills = catalog.ActivitySkills(selected.Keys.ToHashSet(StringComparer.Ordinal), token, out var limited);
        truncated |= limited || selected.Count < activity.Count;
        foreach (var skill in skills)
        {
            token.ThrowIfCancellationRequested();
            var row = selected[skill.Name];
            if (skill.IsBundled ? row.Uses == 0 || row.Source == "profile" : row.Source == "bundled") continue;
            var category = skill.DeclaredCategory ?? skill.Category;
            if (string.IsNullOrWhiteSpace(category) || !SafeLabel(category, known)) category = "general";
            var timestamp = row.Timestamp;
            var source = row.DateSource;
            if (timestamp == null && !skill.IsBundled)
            {
                timestamp = Modified(profile.Resolve(skill.Path));
                if (timestamp != null) source = "file_modified";
            }
            output.Add(new(new(skill.Name, skill.Name, "skill", category, timestamp, row.Uses,
                row.State, skill.IsBundled ? null : row.Creator, row.Pinned, null, source,
                skill.IsBundled ? "bundled" : "profile"), skill.RelatedSkills));
        }
    }

    private static string? Text(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;

    private static bool Flag(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue<bool>(out var flag) && flag;

    private static long? Modified(string path) => FileAccessPolicy.IsRegular(path)
        ? new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds() : null;

    private static (long? Timestamp, string Source) ActivityDate(JsonObject record)
    {
        foreach (var field in DateFields)
        {
            if (record[field] is not JsonValue value) continue;
            var text = value.ToString().Trim();
            if (text.Length is 0 or > 64) continue;
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var epoch) &&
                epoch is >= 0 and < 253402300800)
                return ((long)epoch, field);
            if (text.Length >= 10 && text[4] == '-' && text[7] == '-' &&
                DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
                return (date.ToUnixTimeSeconds(), field);
        }
        return (null, "unknown");
    }
}
