using System.Text.Json;
using System.Text.RegularExpressions;
using Hermes.Context;

namespace Hermes.SkillHub;

public sealed partial class OfficialSkillHub
{
    private static readonly string[] IndexUrls =
    [
        "https://hermes-assets.nousresearch.com/api/skills-index.json",
        "https://hermes-agent.nousresearch.com/docs/api/skills-index.json"
    ];
    private static readonly Regex Slug = new(@"\A[a-z0-9][a-z0-9_-]{0,63}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 16 };
    private const int CacheLimit = 4 * 1024 * 1024;

    private static string? Field(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static HubSkill? Entry(JsonElement item)
    {
        if (Field(item, "source") != "official" || Field(item, "identifier") is not { Length: > 9 and <= 240 } identifier ||
            !identifier.StartsWith("official/", StringComparison.Ordinal))
            return null;
        var segments = identifier.Split('/');
        if (segments.Length is < 2 or > 5 || !segments.All(Slug.IsMatch) || Field(item, "name") != segments[^1])
            return null;
        var category = segments.Length == 2 ? "general" : segments[1];
        var expected = PathFor(identifier);
        var direct = Field(item, "repo") == Repository && Field(item, "path") == expected &&
            (Field(item, "resolved_github_id") is not { Length: > 0 } resolved || resolved == Repository + "/" + expected);

        static string? Display(string? raw, int limit)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var clean = raw.ReplaceLineEndings(" ").Replace('\t', ' ').Trim();
            if (clean.Length > limit || clean.Any(char.IsControl) || SystemPromptBuilder.ContainsSuspiciousInstructions(clean))
                return null;
            return SecretRedactor.Redact(clean);
        }
        var description = Display(Field(item, "description"), 1_024) ?? "Official optional skill";
        var tags = new List<string>();
        if (item.TryGetProperty("tags", out var array) && array.ValueKind == JsonValueKind.Array)
            foreach (var tag in array.EnumerateArray().Take(32))
                if (tag.ValueKind == JsonValueKind.String && Display(tag.GetString(), 80) is { } text)
                    tags.Add(text);
        return new(identifier, segments[^1], category, description, tags.AsReadOnly(), false, direct, direct ? null : External);
    }

    private static HubSkill[] LoadBundled()
    {
        using var stream = typeof(OfficialSkillHub).Assembly.GetManifestResourceStream("Hermes.SkillHub.OfficialCatalog.json")
            ?? throw new InvalidDataException("The bundled official catalog is missing.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return ReadIndex(bytes, default);
    }

    // The full index contains many third-party entries. Only materialize metadata for official rows.
    private static HubSkill[] ReadIndex(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        var reader = new Utf8JsonReader(data.Span, new JsonReaderOptions { MaxDepth = 24 });
        var rows = new Dictionary<string, HubSkill>(StringComparer.Ordinal);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
        var found = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var skills = reader.ValueTextEquals("skills"u8);
            if (!reader.Read()) throw new JsonException();
            if (!skills)
            {
                reader.Skip();
                continue;
            }
            if (found || reader.TokenType != JsonTokenType.StartArray) throw new JsonException();
            found = true;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                token.ThrowIfCancellationRequested();
                if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
                var start = (int)reader.TokenStartIndex;
                var official = false;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var source = reader.ValueTextEquals("source"u8);
                    if (!reader.Read()) throw new JsonException();
                    if (source && reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("official"u8))
                        official = true;
                    reader.Skip();
                }
                var length = (int)reader.BytesConsumed - start;
                if (!official || length > 32_768) continue;
                using var item = JsonDocument.Parse(data.Slice(start, length), Strict);
                if (Entry(item.RootElement) is not { } entry) continue;
                if (!rows.TryAdd(entry.Identifier, entry) || rows.Count > 4_096)
                    throw new InvalidDataException("The official catalog has duplicate identifiers or too many entries.");
            }
        }
        if (reader.Read() || rows.Count == 0)
            throw new InvalidDataException("No valid official skills were found in the index.");
        return rows.Values.ToArray();
    }

    private async Task<HubSkill[]> FetchCatalogAsync(CancellationToken token)
    {
        foreach (var url in IndexUrls)
        {
            token.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                var response = await GetBytesAsync(url, 64 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
                var entries = ReadIndex(response, timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                return entries;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException or IOException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
            }
        }
        throw new IOException("Unable to refresh the official skills index. The previous catalog remains available.");
    }

    private static void CheckCache(FileInfo info)
    {
        if (info.LinkTarget != null || info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            info.Directory is not { Exists: true, LinkTarget: null } folder || folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new UnauthorizedAccessException("Choose a local profile with a regular skills catalog cache.");
    }

    private HubSkill[]? LoadCached()
    {
        if (_cache == null) return null;
        try
        {
            var info = new FileInfo(_cache);
            CheckCache(info);
            var age = DateTime.UtcNow - info.LastWriteTimeUtc;
            if (!info.Exists || info.Length is <= 0 or > CacheLimit || age < TimeSpan.Zero || age > TimeSpan.FromHours(6))
                return null;
            using var stream = info.OpenRead();
            if (stream.Length is <= 0 or > CacheLimit)
                return null;
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return ReadIndex(bytes, default);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return null;
        }
    }

    private async Task CacheAsync(HubSkill[] entries, CancellationToken token)
    {
        if (_cache == null) return;
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            skills = entries.Select(skill => new
            {
                source = "official", name = skill.Name, identifier = skill.Identifier, description = skill.Description,
                tags = skill.Tags, repo = skill.CanPreview ? Repository : "", path = PathFor(skill.Identifier)
            })
        });
        if (body.Length > CacheLimit)
            throw new InvalidDataException("The official catalog metadata exceeds the cache size limit.");
        CheckCache(new FileInfo(_cache));
        var temporary = _cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await WritePrivateAsync(temporary, body, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            CheckCache(new FileInfo(_cache));
            File.Move(temporary, _cache, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
