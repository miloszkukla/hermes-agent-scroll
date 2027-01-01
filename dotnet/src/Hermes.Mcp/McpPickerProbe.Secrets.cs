using System.Text.Json;

namespace Hermes.Mcp;

/// <summary>Exact local values for offline checks and one disposable discovery operation.</summary>
internal sealed class McpPickerSecrets
{
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);
    internal HashSet<string> Substrings { get; } = new(StringComparer.Ordinal);

    internal McpPickerSecrets(McpConfiguration profile)
    {
        foreach (var server in profile.McpServers.Values)
            foreach (var text in server.Headers.Values.Concat(server.Env.Values))
                if (text == null) throw new InvalidDataException("MCP configuration values must be strings.");
                else if (!text.Contains("${", StringComparison.Ordinal))
                    Add(text);
    }

    internal void Add(string value)
    {
        Register(value);
        // Include credentials such as the token in "Bearer <token>".
        if (value.IndexOf(' ') is >= 0 and var split) Register(value[(split + 1)..]);
    }

    private void Register(string value)
    {
        if (value.Length == 0) return;
        // A flag must not hide every path or tool spelling that contains a digit.
        if (value.Length <= 5 && value.ToLowerInvariant() is "0" or "1" or "true" or "false" or "yes" or "no" or "on" or "off")
        {
            _flags.Add(value);
            return;
        }
        Substrings.Add(value);
        Substrings.Add(JsonEncodedText.Encode(value).ToString());
    }

    internal bool Contains(string value) =>
        _flags.Contains(value) || Substrings.Any(secret => value.Contains(secret, StringComparison.Ordinal));
}
