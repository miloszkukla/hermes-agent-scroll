using Hermes.Context;
using ModelContextProtocol.Protocol;

namespace Hermes.Mcp;

public sealed partial class McpSession
{
    // This projection intentionally stores no client references, remote help,
    // prompts, executable definitions or sample data.
    private sealed class ProbeCatalog
    {
        private readonly string _name;
        private readonly ToolFilter _settings;
        private readonly Func<string, bool> _allowed;
        private readonly IReadOnlySet<string>? _selected;
        private readonly Func<string, string> _redact;
        private readonly McpPickerSecrets _secrets;
        private readonly HashSet<string> _aliases = new(StringComparer.Ordinal);
        private readonly List<McpToolInfo> _rows = [];

        internal ProbeCatalog(McpConfiguration profile, string name, ToolFilter settings, Func<string, string> redact,
            McpPickerSecrets secrets)
        {
            _name = name;
            _settings = settings;
            _allowed = settings.Compile(ignoreSelection: true);
            _selected = McpPickerPolicy.Mask(settings);
            _redact = redact;
            _secrets = secrets;

            // Inspect already checks folded server prefixes. Long provider names
            // also use a hash suffix. Check known names without probing a sibling.
            foreach (var (other, config) in profile.McpServers)
            {
                if (other == name || !config.Enabled) continue;
                var permits = config.Tools.Compile();
                if (McpPickerPolicy.Mask(config.Tools) is { } known)
                    foreach (var tool in known.Where(permits)) _aliases.Add(WireName(other, tool));
                if (config.Tools.Resources) Reserve("list_resources", "read_resource");
                if (config.Tools.Prompts) Reserve("list_prompts", "get_prompt");

                void Reserve(string list, string use)
                {
                    if (!permits(list)) return;
                    _aliases.Add(WireName(other, list));
                    if (permits(use)) _aliases.Add(WireName(other, use));
                }
            }
        }

        internal void Consider(Tool tool)
        {
            if (!McpPickerPolicy.SafeName(tool.Name) || !_allowed(tool.Name)) return;
            if ((_settings.Resources && tool.Name is "list_resources" or "read_resource") ||
                (_settings.Prompts && tool.Name is "list_prompts" or "get_prompt"))
                throw new ProbeRefusal("A tool conflicts with a reserved MCP utility name. Check this server's filters.");
            var description = tool.Description ?? tool.Name;
            if (tool.InputSchema.GetRawText().Length > 32_768 || description.Length > 4_096 ||
                SystemPromptBuilder.ContainsSuspiciousInstructions(description) || UnsafeSchema(tool.InputSchema, _secrets.Substrings))
                return;
            Add(tool.Name);
        }

        private bool Visible(string value) =>
            !_secrets.Contains(value) && SecretRedactor.Redact(value) == value && _redact(value) == value;

        private bool Add(string raw, string? requires = null)
        {
            string alias = WireName(_name, raw);
            if (!_allowed(raw) || !Visible(raw) || !Visible(McpPickerPolicy.Alias(raw)) || !Visible(alias))
                return false;
            if (!_aliases.Add(alias))
                throw new ProbeRefusal("MCP names are ambiguous. Narrow the configured filters before selecting tools.");
            if (_rows.Count == MaxTools)
                throw new ProbeRefusal("More than 96 tools are eligible. Narrow the configured filters before selecting tools.");
            _rows.Add(new(raw, _selected?.Contains(raw) ?? true, requires));
            return true;
        }

        internal McpToolList Complete(ServerCapabilities capabilities)
        {
            if (_settings.Resources && capabilities.Resources != null && Add("list_resources"))
                Add("read_resource", "list_resources");
            if (_settings.Prompts && capabilities.Prompts != null && Add("list_prompts"))
                Add("get_prompt", "list_prompts");
            int unavailable = _selected?.Count(name => !_rows.Any(row => row.Name == name)) ?? 0;
            return new(Array.AsReadOnly(_rows.ToArray()), unavailable);
        }
    }
}
