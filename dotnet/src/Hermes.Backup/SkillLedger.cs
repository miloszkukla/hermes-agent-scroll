using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hermes.Tools;

namespace Hermes.Backup;

public static partial class ProfileBackup
{
    private const string SkillLedger = "skills/.usage.json";

    private static void SaveSkillLedger(FileAccessPolicy source, FileAccessPolicy destination, CancellationToken token, bool restoring)
    {
        JsonObject ledger;
        try { ledger = SkillUsage.Load(source); }
        catch (JsonException) { throw new InvalidDataException("Cannot read the selected skill usage ledger."); }

        // Match against the guides actually staged or supplied by this build.
        // Never preserve arbitrary record names, string metadata or extensions.
        var catalog = new SkillCatalog(destination.Root);
        var names = ledger.Select(entry => entry.Key).Where(SkillSegment).ToHashSet(StringComparer.Ordinal);
        var skills = catalog.ActivitySkills(names, token, out _);
        var cleaned = new JsonObject();
        foreach (var skill in skills.OrderBy(skill => skill.Name, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (ledger[skill.Name] is not JsonObject record) continue;
            string origin = skill.IsBundled ? "bundled" : "profile";
            if (record["source"] != null && Text(record["source"]) != origin) continue;
            string? state = Text(record["state"]);
            if (state is not (null or "active" or "stale")) continue;
            var row = new JsonObject { ["source"] = origin, ["state"] = state ?? "active" };
            // Curator pins and prior packages stay with the original profile. Do
            // not re-enroll any restored guide as a locally created agent skill.
            string? creator = Text(record["created_by"]);
            if (!skill.IsBundled && creator is "agent" or "learn" or "import" or "hub")
                row["created_by"] = restoring && creator == "agent" ? "import" : creator;
            foreach (string key in new[] { "pinned", "agent_created" })
                if (record[key] is JsonValue flag && flag.TryGetValue<bool>(out var value))
                    row[key] = value;
            foreach (string key in new[] { "use_count", "view_count", "patch_count", "patch_generation" })
                if (record[key] is JsonValue count) row[key] = SkillUsage.Count(count);
            foreach (string key in new[] { "created_at", "last_activity_at", "last_used_at", "last_patched_at", "last_viewed_at" })
                if (record[key] is JsonValue timestamp && Date(timestamp) is { } date)
                    row[key] = date.ToString("O", CultureInfo.InvariantCulture);
            cleaned[skill.Name] = row;
        }
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(cleaned);
        if (bytes.Length > LimitFor(SkillLedger))
            throw new InvalidDataException("The selected skill usage ledger exceeds 2 MiB.");
        destination.WriteAtomic(SkillLedger, bytes, replace: false);

        static string? Text(JsonNode? node) =>
            node is JsonValue scalar && scalar.TryGetValue<string>(out string? text) ? text : null;

        static DateTimeOffset? Date(JsonValue value)
        {
            if (value.TryGetValue<long>(out var seconds) && seconds is >= 0 and < 253402300800)
                return DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (Text(value) is not { Length: >= 10 and <= 40 } text) return null;
            return DateTimeOffset.TryParseExact(text, ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd"],
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
                ? date : null;
        }
    }
}
