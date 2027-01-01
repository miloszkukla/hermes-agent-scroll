using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hermes.Messaging;

/// <summary>A durable choice names only a public alias and a fingerprint of its approved route.</summary>
public sealed record MessagingModelSelection(string Alias, string Fingerprint)
{
    public static MessagingModelSelection Reset { get; } = new("", "");
}

/// <summary>Operator-authorized model IDs on a single existing provider. No endpoint or credential overrides.</summary>
public sealed class MessagingModels
{
    internal const string Variable = "HERMES_MESSAGING_MODELS";
    private const string Invalid = "Check HERMES_MESSAGING_MODELS. Supply unique aliases and exact model IDs for each profile.";
    private sealed record Mapping(string Profile, string Alias, string Model);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };
    private readonly Dictionary<string, (MessagingModelSelection Selection, string Id)> _choices = new(StringComparer.Ordinal);

    private MessagingModels() { }

    public static MessagingModels Load(string profile, string protocol, string endpoint, string keyVariable,
        Func<string, string?>? read = null)
    {
        var result = new MessagingModels();
        foreach (var item in Parse((read ?? Environment.GetEnvironmentVariable)(Variable)))
        {
            if (item.Profile != profile) continue;
            var binding = JsonSerializer.SerializeToUtf8Bytes(new[]
            {
                profile, protocol, endpoint.TrimEnd('/'), keyVariable, item.Alias, item.Model
            });
            var selection = new MessagingModelSelection(item.Alias, Convert.ToHexString(SHA256.HashData(binding)));
            result._choices.Add(item.Alias, (selection, item.Model));
        }
        return result;
    }

    public IReadOnlyList<string> Aliases => _choices.Keys.Order(StringComparer.Ordinal).ToArray();

    public MessagingModelSelection? Select(string alias) =>
        _choices.TryGetValue(alias, out var item) ? item.Selection : null;

    public string? Resolve(MessagingModelSelection choice) =>
        _choices.TryGetValue(choice.Alias, out var item) && item.Selection == choice ? item.Id : null;

    internal static void Validate(Func<string, string?> read) => Parse(read(Variable));

    internal static bool ValidAlias(string value) =>
        value.Length is >= 1 and <= 48 && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_');

    private static Mapping[] Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        if (json.Length > 64 * 1024) throw new InvalidOperationException(Invalid);
        Mapping[] entries;
        try { entries = JsonSerializer.Deserialize<Mapping[]>(json, Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new InvalidOperationException(Invalid); }
        if (entries.Length > 256) throw new InvalidOperationException(Invalid);
        var profiles = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var item in entries)
        {
            if (item == null || item.Profile.Length is < 1 or > 64 || !char.IsAsciiLetterOrDigit(item.Profile[0]) ||
                !item.Profile.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                !ValidAlias(item.Alias) || item.Alias is "reset" or "default" or "list" ||
                item.Model.Length is < 1 or > 256 || !char.IsAsciiLetterOrDigit(item.Model[0]) ||
                !item.Model.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '/' or ':' or '.') ||
                item.Model.Contains("//") || item.Model.Contains(".."))
                throw new InvalidOperationException(Invalid);
            if (!profiles.TryGetValue(item.Profile, out var aliases))
                profiles[item.Profile] = aliases = new(StringComparer.Ordinal);
            if (aliases.Count >= 16 || !aliases.Add(item.Alias)) throw new InvalidOperationException(Invalid);
        }
        return entries;
    }
}
