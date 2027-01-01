namespace Hermes.Application;

internal enum ToolProgressMode { Off, New, All, Verbose }

/// <summary>Local display policy only. The stored level survives a focus toggle in this client.</summary>
internal sealed record ToolProgressDisplay(ToolProgressMode Level = ToolProgressMode.All, bool Focus = false)
{
    internal const string Usage = "Use /verbose [off|new|all|verbose] or /verbose focus [on|off|status].";
    internal ToolProgressMode Mode => Focus ? ToolProgressMode.Off : Level;
    internal string Status => Focus ? $"Focus on · /verbose focus off restores {Level.ToString().ToLowerInvariant()}." :
        $"Focus off · Tool progress {Level.ToString().ToLowerInvariant()}.";

    internal (ToolProgressDisplay Display, string Message) Choose(string argument)
    {
        if (argument.Length > 128 || argument.Any(char.IsControl)) throw new ArgumentException(Usage);
        var words = argument.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words is ["focus"] or ["focus", _])
        {
            bool enabled;
            switch (words.ElementAtOrDefault(1))
            {
                case "status" or "show" or "?": return (this, Status);
                case null or "toggle": enabled = !Focus; break;
                case "on" or "enable" or "enabled" or "true" or "yes" or "1": enabled = true; break;
                case "off" or "disable" or "disabled" or "false" or "no" or "0": enabled = false; break;
                default: throw new ArgumentException(Usage);
            }
            var display = this with { Focus = enabled };
            return (display, display.Status);
        }

        var level = words switch
        {
            [] => Mode switch
            {
                ToolProgressMode.Off => ToolProgressMode.New,
                ToolProgressMode.New => ToolProgressMode.All,
                ToolProgressMode.All => ToolProgressMode.Verbose,
                _ => ToolProgressMode.Off
            },
            ["off"] => ToolProgressMode.Off,
            ["new"] => ToolProgressMode.New,
            ["all"] => ToolProgressMode.All,
            ["verbose"] => ToolProgressMode.Verbose,
            _ => throw new ArgumentException(Usage)
        };
        string explanation = level switch
        {
            ToolProgressMode.Off => "show the final answer without tool lines",
            ToolProgressMode.New => "skip consecutive repeats",
            ToolProgressMode.All => "show every tool call",
            _ => "show results by status and elapsed time"
        };
        return (new(level), $"Tool progress {level.ToString().ToUpperInvariant()} · {explanation}. Logging is unchanged.");
    }

    internal bool WouldShow(string? name, string? previous) =>
        Level != ToolProgressMode.Off && (Level != ToolProgressMode.New || name == null || name != previous);

    internal static string? HiddenSummary(int count) => count > 0
        ? $"{count} tool {(count == 1 ? "line" : "lines")} hidden · /verbose focus off to show tool progress" : null;

    // A provider can invent names. These groups accept arbitrary suffixes, so show only a fixed family.
    internal static string Name(string? name) => Toolsets.Group(name ?? "") switch
    {
        Toolset.None => "tool",
        Toolset.Board => "kanban",
        Toolset.Mcp => "MCP tool",
        Toolset.A2A => "A2A tool",
        _ => name!
    };

    internal static string Result(string? name, bool error, long? milliseconds)
    {
        string result = error ? "error" : "completed";
        string time = milliseconds is >= 0 ? $" · {milliseconds} ms" : "";
        return $"{Name(name)} · {result}{time}";
    }
}
