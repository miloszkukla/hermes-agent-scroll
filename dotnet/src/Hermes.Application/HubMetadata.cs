using System.Text.Json;
using System.Text.RegularExpressions;
using Hermes.LocalModels;

namespace Hermes.Application;

/// <summary>Extract only display-safe identifiers, counts and immutable GGUF file metadata.</summary>
internal static partial class HubMetadata
{
    internal static IReadOnlyList<HubHit> Search(byte[] utf8) => Read(utf8, root =>
    {
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > 20) throw Invalid();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hits = new List<HubHit>();
        foreach (var hit in root.EnumerateArray())
        {
            CheckFields(hit);
            string? id = Text(hit, "id");
            if (!HubNames.Repository(id) || !Public(hit, search: true) || !Matches(hit, id!) ||
                !Integer(hit, "downloads", out long downloads) || !Integer(hit, "likes", out long likes)) continue;
            if (!names.Add(id!)) throw Invalid();
            hits.Add(new HubHit(id!, downloads, likes));
        }
        return hits.AsReadOnly();
    });

    internal static HubRepository Inspect(string repository, byte[] utf8, LocalHardware hardware) => Read(utf8, root =>
    {
        CheckFields(root);
        if (!HubNames.Repository(repository) || !Public(root, search: false) ||
            Text(root, "id") != repository || !Matches(root, repository) ||
            Text(root, "sha") is not { } commit || !HubNames.Commit(commit) ||
            !root.TryGetProperty("siblings", out var siblings) || siblings.ValueKind != JsonValueKind.Array ||
            siblings.GetArrayLength() > 4096) throw Invalid();

        // Null denotes a file. Directory prefixes retain their exact spelling.
        var paths = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var families = new Dictionary<string, Family>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in siblings.EnumerateArray())
        {
            CheckFields(item);
            if (Text(item, "rfilename") is not { Length: > 0 and <= 384 } path || !paths.TryAdd(path, null)) throw Invalid();
            // The repository also contains ancillary files such as .gitattributes. Never
            // expose their path, contents, descriptions or any publisher-provided URL.
            if (!path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) continue;
            if (!HubNames.Path(path)) throw Invalid();
            for (int i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
            {
                string directory = path[..i];
                if (!paths.TryAdd(directory, directory) && paths[directory] != directory) throw Invalid();
            }
            if (Companion().IsMatch(path)) continue;

            var (stem, number, count) = Part(path);
            if (number == 1 && !HubNames.ModelPath(path)) throw Invalid();
            if (!families.TryGetValue(stem, out var family))
            {
                if (families.Count >= 256) throw Invalid();
                families.Add(stem, family = new Family(stem, count));
            }
            family.Add(stem, number, count, Member(item, path));
        }
        var builds = families.Values.Select(group => group.Build(repository, commit, hardware))
            .OrderByDescending(build => build.Bytes).ThenBy(build => build.FirstPath, StringComparer.Ordinal);
        return new HubRepository(repository, commit, builds);
    });

    private static HubMember Member(JsonElement item, string path)
    {
        if (!Integer(item, "size", out long bytes) || bytes is < 1 or > GgufReader.MaxFileBytes ||
            !item.TryGetProperty("lfs", out var lfs) || lfs.ValueKind != JsonValueKind.Object ||
            !Integer(lfs, "size", out long size) || bytes != size ||
            Text(lfs, "sha256") is not { } hash || !HubNames.Digest(hash) ||
            lfs.EnumerateObject().Any(p => p.Name is not ("size" or "sha256" or "pointerSize")))
            throw Invalid();
        return new HubMember(path, bytes, hash);
    }

    private static readonly Dictionary<string, string> Fields = new[]
    {
        "id", "modelId", "private", "gated", "disabled", "downloads", "likes", "sha", "siblings",
        "rfilename", "size", "lfs", "error", "truncated", "partial", "siblingsTruncated", "nextPageToken"
    }.ToDictionary(key => key, StringComparer.OrdinalIgnoreCase);

    private static void CheckFields(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) throw Invalid();
        foreach (var field in item.EnumerateObject())
        {
            if (!Fields.TryGetValue(field.Name, out var name)) continue;
            if (name != field.Name ||
                (name is "error" or "nextPageToken" && field.Value.ValueKind != JsonValueKind.Null) ||
                (name is "truncated" or "partial" or "siblingsTruncated" && field.Value.ValueKind != JsonValueKind.False))
                throw Invalid();
        }
    }

    private static bool Public(JsonElement model, bool search) =>
        model.TryGetProperty("private", out var hidden) && hidden.ValueKind == JsonValueKind.False &&
        (model.TryGetProperty("gated", out var gate) ? gate.ValueKind == JsonValueKind.False : search) &&
        (model.TryGetProperty("disabled", out var disabled) ? disabled.ValueKind == JsonValueKind.False : search);

    private static bool Matches(JsonElement model, string id) =>
        !model.TryGetProperty("modelId", out var alias) || (alias.ValueKind == JsonValueKind.String && alias.GetString() == id);

    private static string? Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Integer(JsonElement item, string key, out long value)
    {
        value = 0;
        return item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number &&
            v.TryGetInt64(out value) && value >= 0;
    }

    private static T Read<T>(byte[] utf8, Func<JsonElement, T> parse)
    {
        if (utf8 is not { Length: > 0 and <= 4 * 1024 * 1024 }) throw Invalid();
        try
        {
            // Validate every string, including ignored fields, and bound token count before
            // allocating the DOM. JsonDocument otherwise decodes UTF-8 lazily.
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = 48 });
            int remaining = 262144;
            while (reader.Read())
            {
                if (--remaining < 0) throw Invalid();
                if (reader.TokenType is JsonTokenType.PropertyName or JsonTokenType.String) _ = reader.GetString();
            }
            using var document = JsonDocument.Parse(utf8,
                new JsonDocumentOptions { MaxDepth = 48, AllowDuplicateProperties = false });
            return parse(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or
            OverflowException or RegexMatchTimeoutException)
        {
            // Parsing exceptions can contain publisher-controlled text. Do not retain them.
            throw Invalid();
        }
    }

    private static InvalidDataException Invalid() =>
        new("The public model metadata is incomplete, ambiguous or unsupported.");
}
