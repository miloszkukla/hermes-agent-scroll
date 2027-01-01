namespace Hermes.Mcp;

internal sealed record McpServerInfo(string Name, bool Local, bool Enabled, int? SelectedCount,
    bool Resources, bool Prompts);

internal sealed record McpToolInfo(string Name, bool Selected, string? Requires = null);

internal sealed record McpOverview(bool Enabled, IReadOnlyList<McpServerInfo> Servers);

internal sealed record McpToolList(IReadOnlyList<McpToolInfo> Tools, int Unavailable);
