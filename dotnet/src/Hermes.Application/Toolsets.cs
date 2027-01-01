namespace Hermes.Application;

/// <summary>Profile-level groups can narrow the tools offered by any native chat surface.</summary>
[Flags]
public enum Toolset
{
    None = 0,
    Files = 1,
    Terminal = 2,
    Skills = 4,
    Memory = 8,
    History = 16,
    Planning = 32,
    Routines = 64,
    Board = 128,
    Delegation = 256,
    Web = 512,
    Mcp = 1024,
    Clarify = 2048,
    Images = 4096,
    A2A = 8192,
    Desktop = 16384,
    All = Files | Terminal | Skills | Memory | History | Planning | Routines | Board | Delegation | Web | Mcp | Clarify | Images | A2A | Desktop
}

public static class Toolsets
{
    public static bool Allows(this Preferences settings, Toolset group) => (settings.DisabledToolsets & group) == 0;

    public static bool Allows(this Preferences settings, string tool)
    {
        var group = Group(tool);
        return group != Toolset.None && settings.Allows(group);
    }

    public static Toolset Group(string tool) =>
        tool switch
        {
            "read_file" or "search_files" or "write_file" or "patch" or "vision_analyze" => Toolset.Files,
            "terminal" or "process_manage" or "execute_code" => Toolset.Terminal,
            "skills_list" or "skill_view" or "skill_manage" => Toolset.Skills,
            "memory" => Toolset.Memory,
            "session_search" => Toolset.History,
            "image_generate" => Toolset.Images,
            "set_theme" or "focus_pane" or "desktop_preview" => Toolset.Desktop,
            "todo_list" => Toolset.Planning,
            "cronjob_manage" => Toolset.Routines,
            "clarify" => Toolset.Clarify,
            "delegate_task" => Toolset.Delegation,
            "web_search" or "web_extract" => Toolset.Web,
            "browser_navigate" or "browser_snapshot" or "browser_click" or "browser_back" or "browser_scroll" => Toolset.Web,
            _ when tool.StartsWith("kanban_", StringComparison.Ordinal) => Toolset.Board,
            _ when tool.StartsWith("mcp__", StringComparison.Ordinal) => Toolset.Mcp,
            _ when tool.StartsWith("a2a_", StringComparison.Ordinal) => Toolset.A2A,
            _ => Toolset.None
        };

    public static Toolset Parse(string? names)
    {
        if (string.IsNullOrWhiteSpace(names)) return Toolset.None;
        var disabled = Toolset.None;
        foreach (var name in names.Split(',', StringSplitOptions.TrimEntries))
        {
            if (name.Length == 0 || !char.IsAsciiLetter(name[0]) ||
                !Enum.TryParse<Toolset>(name, true, out var value) || !Enum.IsDefined(value))
                throw new ArgumentException("Choose toolsets from " + string.Join(", ", Enum.GetNames<Toolset>()) + ".");
            disabled |= value;
        }
        return disabled;
    }
}
