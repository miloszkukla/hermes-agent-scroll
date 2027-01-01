using System.Text;
using System.Text.Json;
using Hermes.Context;

namespace Hermes.Mcp;

/// <summary>Offline picker policy. Never resolves credentials, tests paths or opens a transport.</summary>
internal static class McpPickerPolicy
{
    private const int MaxTools = 96;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static bool SafeName(string? name) => name is { Length: > 0 and <= 256 } &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '/') &&
        SecretRedactor.Redact(name) == name;

    // ASCII punctuation folds to '_' in McpSession.WireName, before length-dependent hashing.
    internal static string Alias(string name) => name.Replace('.', '_').Replace('-', '_').Replace('/', '_');

    internal static IReadOnlySet<string>? Mask(ToolFilter filter)
    {
        if (filter == null)
            throw InvalidMask();
        var value = filter.Selected;
        if (value.ValueKind == JsonValueKind.Undefined)
            return null;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaxTools)
            throw InvalidMask();

        var names = new HashSet<string>(StringComparer.Ordinal);
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw InvalidMask();
            string name;
            try { name = item.GetString()!; }
            catch (InvalidOperationException) { throw InvalidMask(); } // Unpaired escaped surrogate.
            if (!SafeName(name) || !names.Add(name) || !aliases.Add(Alias(name)))
                throw InvalidMask();
        }
        return names;
    }

    private static InvalidDataException InvalidMask() =>
        new("MCP selection requires up to 96 distinct, unambiguous ASCII tool names.");

    internal static McpOverview Inspect(string json)
    {
        var config = Read(json);
        var servers = config.McpServers.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair =>
        {
            var server = pair.Value;
            return new McpServerInfo(pair.Key, server.Command != null, server.Enabled, Mask(server.Tools)?.Count,
                server.Tools.Resources, server.Tools.Prompts);
        }).ToArray();
        return new(config.Enabled, Array.AsReadOnly(servers));
    }

    private static McpConfiguration Read(string json)
    {
        try
        {
            if (string.IsNullOrEmpty(json) || json.Length > 262_144 || StrictUtf8.GetByteCount(json) > 262_144)
                throw new InvalidDataException("MCP configuration must be valid UTF-8 up to 256 KiB.");
            var config = McpConfiguration.Parse(json);
            var secrets = new McpPickerSecrets(config);
            var prefixes = new List<string>();
            foreach (var (name, server) in config.McpServers)
            {
                if (!SafeName(name) || secrets.Contains(name) || secrets.Contains(Alias(name)))
                    throw new InvalidDataException("MCP management requires safe ASCII server names.");
                if (Mask(server.Tools)?.Any(raw => secrets.Contains(raw) || secrets.Contains(Alias(raw)) ||
                    secrets.Contains(McpSession.WireName(name, raw))) == true)
                    throw InvalidMask();
                var prefix = Alias(name) + "__";
                if (prefixes.Any(p => prefix.StartsWith(p, StringComparison.Ordinal) ||
                    p.StartsWith(prefix, StringComparison.Ordinal)))
                    throw new InvalidDataException("MCP server aliases are ambiguous.");
                prefixes.Add(prefix);
                _ = server.Tools.Compile();
                _ = server.StartupRequest(name);
            }
            return config;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException("Invalid MCP configuration.");
        }
    }

    private static ServerConfig Target(string json, string server)
    {
        var config = Read(json);
        if (!config.Enabled || server == null || !config.McpServers.TryGetValue(server, out var target))
            throw new InvalidDataException("Check that MCP is enabled and select an existing server.");
        return target;
    }

    internal static string SetEnabled(string json, string server, bool enabled)
    {
        _ = Target(json, server);
        return Patch(json, ["mcp_servers", server, "enabled"], enabled ? "true" : "false");
    }

    internal static string SelectTools(string json, string server, IReadOnlyList<string> selected)
    {
        var target = Target(json, server);
        if (!target.Enabled)
            throw new InvalidDataException("Enable the MCP server before selecting tools.");
        var count = selected?.Count ?? throw InvalidMask();
        if (count is < 0 or > MaxTools)
            throw InvalidMask();
        var allowed = target.Tools.Compile(ignoreSelection: true);
        var names = new string[count];
        for (var i = 0; i < names.Length; i++)
        {
            var name = selected[i];
            if (!SafeName(name) || !allowed(name))
                throw InvalidMask();
            names[i] = name;
        }
        return Patch(json, ["mcp_servers", server, "tools", "selected"], JsonSerializer.Serialize(names));
    }

    private static string Patch(string json, string[] path, string value)
    {
        var bytes = StrictUtf8.GetBytes(json);
        var reader = new Utf8JsonReader(bytes);
        reader.Read();
        var (start, end, replacement) = Locate(ref reader, path, value);
        var updated = string.Concat(StrictUtf8.GetString(bytes, 0, start), replacement,
            StrictUtf8.GetString(bytes, end, bytes.Length - end));
        _ = Read(updated);
        return updated;
    }

    // Only descend into exact decoded property names. Splice a single token, or append the
    // missing property before the object's trailing whitespace. Preserve every unrelated byte.
    private static (int Start, int End, string Replacement) Locate(ref Utf8JsonReader reader,
        ReadOnlySpan<string> path, string value)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("Invalid MCP policy target.");
        var insert = checked((int)reader.BytesConsumed);
        var comma = "";
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var match = reader.ValueTextEquals(path[0]);
            reader.Read();
            if (match && path.Length > 1)
                return Locate(ref reader, path[1..], value);
            var start = checked((int)reader.TokenStartIndex);
            reader.Skip();
            insert = checked((int)reader.BytesConsumed);
            if (match)
                return (start, insert, value);
            comma = ",";
        }

        // Target() already established both mcp_servers and the exact server.
        if (path.Length > 1)
            value = "{\"selected\":" + value + "}";
        return (insert, insert, comma + "\"" + path[0] + "\":" + value);
    }
}
