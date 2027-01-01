namespace Hermes.Application;

internal enum ToolControlKind { Catalog, Groups, Enable, Disable, Mcp, ManageMcp, Reload, ReloadSkills, ReloadMcp }

internal sealed record ToolControlCommand
{
    internal const string Hint = "Use tool controls directly in an idle private chat. Nothing was sent or changed.";
    internal const string Usage = "Use /tools, /tools list [GROUP...], /tools enable|disable GROUP..., /toolsets, /mcp [list|status|manage] or /reload [mcp|skills].";
    internal ToolControlKind Kind { get; }
    internal Toolset Groups { get; }
    internal bool ChangesPolicy => Kind is ToolControlKind.Enable or ToolControlKind.Disable or ToolControlKind.ManageMcp;
    internal static readonly IReadOnlyList<Toolset> Names = Array.AsReadOnly(
        Enum.GetValues<Toolset>().Where(g => g is not (Toolset.All or Toolset.None)).ToArray());

    private ToolControlCommand(ToolControlKind kind, Toolset groups = Toolset.None)
    {
        Kind = kind;
        Groups = groups;
    }

    internal static bool Matches(ReadOnlySpan<char> text)
    {
        text = text.TrimStart();
        int at = 0;
        while (at < text.Length && !char.IsWhiteSpace(text[at])) at++;
        var word = text[..at];
        return word.Equals("/tools", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("/toolsets", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("/mcp", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("/reload", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("/reload-mcp", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("/reload-skills", StringComparison.OrdinalIgnoreCase);
    }

    internal static ToolControlCommand Parse(string text)
    {
        if (text.Length > 512 || text.Any(c => c is not (' ' or '/' or ',' or '-') && !char.IsAsciiLetterOrDigit(c)))
            throw new ArgumentException(Usage);
        var words = text.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words switch
        {
            ["/tools"] => new(ToolControlKind.Catalog),
            ["/toolsets"] or ["/toolsets", "list"] or ["/tools", "list"] => new(ToolControlKind.Groups, Toolset.All),
            ["/tools", "list", .. var names] => new(ToolControlKind.Groups, ParseGroups(names)),
            ["/tools", "enable", .. var names] => new(ToolControlKind.Enable, ParseGroups(names)),
            ["/tools", "disable", .. var names] => new(ToolControlKind.Disable, ParseGroups(names)),
            ["/mcp"] or ["/mcp", "list" or "status"] => new(ToolControlKind.Mcp),
            ["/mcp", "manage"] => new(ToolControlKind.ManageMcp),
            ["/reload"] => new(ToolControlKind.Reload),
            ["/reload", "mcp"] or ["/reload-mcp"] => new(ToolControlKind.ReloadMcp),
            ["/reload", "skills"] or ["/reload-skills"] => new(ToolControlKind.ReloadSkills),
            _ => throw new ArgumentException(Usage)
        };
    }

    private static Toolset ParseGroups(string[] names)
    {
        var groups = Toolset.None;
        foreach (var chunk in string.Join(' ', names).Split(',', StringSplitOptions.TrimEntries))
        {
            foreach (var name in chunk.Split(' '))
            {
                var group = Names.FirstOrDefault(g => g.ToString().Equals(name, StringComparison.OrdinalIgnoreCase));
                if (group == Toolset.None || (groups & group) != 0)
                    throw new ArgumentException("Choose each group once by name. Use /toolsets to see the available groups.");
                groups |= group;
            }
        }
        return groups;
    }
}
