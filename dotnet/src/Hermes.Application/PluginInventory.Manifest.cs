using System.Text;
using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Hermes.Application;

internal sealed partial class PluginReader
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private static string Decode(byte[] bytes) =>
        Utf8.GetString(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? bytes.AsSpan(3) : bytes);

    private static (string? Name, string? Version) ReadJson(byte[] bytes)
    {
        using var document = JsonDocument.Parse(Decode(bytes), new JsonDocumentOptions
        {
            AllowDuplicateProperties = false,
            MaxDepth = 16
        });
        var root = document.RootElement;
        if (root.GetProperty("$schema").GetString() != "https://agent-plugins.org/schemas/1.0.0/plugin.schema.json")
            throw new InvalidDataException();
        foreach (var field in root.EnumerateObject())
        {
            var value = field.Value;
            bool valid = field.Name switch
            {
                "version" or "description" or "homepage" or "repository" or "license" => value.ValueKind == JsonValueKind.String,
                "keywords" => value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String),
                "author" => value.EnumerateObject().All(item => item.Name is "name" or "email" or "url" &&
                    item.Value.ValueKind == JsonValueKind.String),
                "extensions" => value.ValueKind != JsonValueKind.Object ||
                    value.EnumerateObject().All(item => item.Value.ValueKind == JsonValueKind.Object),
                _ => true
            };
            if (!valid) throw new InvalidDataException();
        }
        string? name = root.GetProperty("name").GetString();
        if (name is not { Length: > 0 and <= 64 } || !char.IsAsciiLetterOrDigit(name[^1]) ||
            name.Any(c => c != '.' && c != '-' && !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c)) ||
            name.Contains("--", StringComparison.Ordinal))
            throw new InvalidDataException();
        if (!root.TryGetProperty("version", out var version)) return (name, null);
        return (name, version.GetString() ?? throw new InvalidDataException());
    }

    // Consume a single mapping, without constructing a YAML object graph or evaluating tags.
    // Other fields are parsed for structure only. Preserve version spelling, e.g. 1.10.
    private (string? Name, string? Version) ReadYaml(byte[] bytes, HashSet<string>? enabled = null,
        HashSet<string>? disabled = null)
    {
        var parser = new Parser(new StringReader(Decode(bytes)));
        string? name = null, version = null;
        int remaining = 16_384;
        ParsingEvent Next()
        {
            token.ThrowIfCancellationRequested();
            if (--remaining < 0 || !parser.MoveNext() || parser.Current is null or AnchorAlias ||
                parser.Current is NodeEvent node && (!node.Anchor.IsEmpty || !node.Tag.IsEmpty))
                throw new InvalidDataException();
            return parser.Current;
        }

        void Read(ParsingEvent value, int depth, string scope = "")
        {
            if (depth > 16) throw new InvalidDataException();
            if (value is SequenceStart)
            {
                if (scope != "") throw new InvalidDataException();
                while (Next() is var item && item is not SequenceEnd) Read(item, depth + 1);
                return;
            }
            if (value is Scalar && scope == "") return;
            if (value is not MappingStart) throw new InvalidDataException();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            while (Next() is var key && key is not MappingEnd)
            {
                if (key is not Scalar field || field.Value == "<<" || !keys.Add(field.Value))
                    throw new InvalidDataException();
                var child = Next();
                if (scope == "manifest" && field.Value is "name" or "version")
                {
                    if (child is not Scalar scalar) throw new InvalidDataException();
                    if (field.Value == "name") name = scalar.Value;
                    else version = scalar.Value;
                }
                else if (scope == "config" && field.Value == "plugins")
                    Read(child, depth + 1, "plugins");
                else if (scope == "plugins" && field.Value is "enabled" or "disabled")
                {
                    if (child is not SequenceStart) throw new InvalidDataException();
                    var entries = field.Value == "enabled" ? enabled! : disabled!;
                    while (Next() is var item && item is not SequenceEnd)
                    {
                        if (item is not Scalar entry || entry.Value.Length is 0 or > 512 || entries.Count >= 1024)
                            throw new InvalidDataException();
                        entries.Add(entry.Value);
                    }
                }
                else Read(child, depth + 1);
            }
        }

        if (Next() is not StreamStart) throw new InvalidDataException();
        var start = Next();
        if (start is StreamEnd && enabled != null) return default;
        if (start is not DocumentStart) throw new InvalidDataException();
        Read(Next(), 1, enabled == null ? "manifest" : "config");
        if (Next() is not DocumentEnd || Next() is not StreamEnd) throw new InvalidDataException();
        return (name, version);
    }
}
