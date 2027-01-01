using System.Globalization;

namespace Hermes.Application;

internal enum HelpSurface
{
    PrivateTerminal, ConnectedTerminal, LocalTerminal,
    PrivateDesktop, ConnectedDesktop, LocalDesktop, Group, History
}

/// <summary>Local help text only. Never resolve a replacement as a command.</summary>
internal static class CommandHelp
{
    internal const int Limit = 128;
    internal const string InvalidQuery = "Enter a single search phrase of up to 128 characters.";
    internal const string NoResults = "No matching commands. Try /help.";
    internal const string NoSkills = "No skill shortcuts are available here.";

    internal static bool Valid(string query) => query.Length <= Limit && !query.Any(c => char.IsControl(c) ||
        char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    internal static bool Skills(string query) => query.Equals("skills", StringComparison.OrdinalIgnoreCase) ||
        query.Equals("skill", StringComparison.OrdinalIgnoreCase);

    internal static bool Matches(string name, string category, string help, string query) =>
        help.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        category.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        name.Replace('_', '-').Contains(query.Replace('_', '-'), StringComparison.OrdinalIgnoreCase);

    internal static bool IsHelp(ReadOnlySpan<char> line)
    {
        var verb = Verb(line);
        return verb.Equals("/help", StringComparison.OrdinalIgnoreCase) || verb.Equals("/?", StringComparison.Ordinal);
    }

    private static ReadOnlySpan<char> Verb(ReadOnlySpan<char> line)
    {
        line = line.TrimStart();
        int at = 0;
        while (at < line.Length && !char.IsWhiteSpace(line[at])) at++;
        return line[..at];
    }

    private static string Key(ReadOnlySpan<char> name) =>
        name.TrimStart('/').ToString().ToLowerInvariant().Replace('_', '-');

    // Keys match the 27 retired spellings in hermes_cli/commands.py at 3adeaf68.
    // These are descriptions, never executable aliases. Some spellings are still native actions.
    internal static bool Retired(ReadOnlySpan<char> line)
    {
        var verb = Verb(line);
        return verb.Length is >= 2 and <= 32 && verb[0] == '/' && verb[1] != '/' && Key(verb) is
            "set-home" or "platform" or "gateway" or "snapshot" or "snap" or "export" or "import" or
            "sessions" or "session" or "switch" or "reload-mcp" or "reload-skills" or "focus" or
            "battery" or "indicator" or "egress" or "codex-runtime" or "hatch" or "generate-pet" or
            "subgoal" or "commands" or "topup" or "subscription" or "upgrade" or "heartbeat" or "hb" or "proactive";
    }

    internal static string? Migration(ReadOnlySpan<char> line, HelpSurface surface)
    {
        if (!Retired(line)) return null;
        var verb = Verb(line);
        string name = Key(verb);
        bool direct = surface is HelpSurface.PrivateDesktop or HelpSurface.PrivateTerminal;
        bool connected = surface is HelpSurface.ConnectedDesktop or HelpSurface.ConnectedTerminal;
        bool terminal = surface is HelpSurface.PrivateTerminal or HelpSurface.LocalTerminal or HelpSurface.ConnectedTerminal;
        if (!verb.Contains('_') && (direct && name is "set-home" or "export" or "reload-mcp" or "reload-skills" or "subgoal" ||
            surface == HelpSurface.PrivateTerminal && name == "sessions" ||
            connected && name is "subgoal" or "heartbeat"))
            return null;

        string? hint = name switch
        {
            "commands" => "Use /help [TEXT] to search commands.",
            "session" or "switch" or "sessions" when direct || connected => "Use /resume to find a chat.",
            "platform" or "gateway" when direct => "Use /platforms instead.",
            "set-home" when direct => "Use /sethome to review a Telegram destination.",
            "snapshot" or "snap" when surface == HelpSurface.PrivateDesktop =>
                "Use /backup for a portable profile archive or /checkpoints for recent file edits.",
            "snapshot" or "snap" when surface == HelpSurface.PrivateTerminal =>
                "Use /checkpoints for recent file edits. For profile archives, see hermes-dotnet backup outside chat.",
            "import" when surface == HelpSurface.PrivateDesktop => "Use /restore to open a portable backup in a new profile.",
            "import" when surface == HelpSurface.PrivateTerminal => "See hermes-dotnet sessions import outside chat for a transcript.",
            "reload-mcp" when direct => "Use /reload mcp for an offline configuration check.",
            "reload-skills" when direct => "Use /reload skills to inspect the local skill index.",
            "focus" when direct => "Use /verbose focus [on|off|status] instead of /focus.",
            "battery" or "indicator" when terminal => $"Use /statusbar {name} instead of /{name}.",
            "battery" or "indicator" => "Battery and indicator options are terminal-only.",
            "egress" => "There is no network egress report in this client.",
            "codex-runtime" when surface == HelpSurface.PrivateDesktop => "Use /codex to start a separate Linux text chat.",
            "codex-runtime" when surface == HelpSurface.PrivateTerminal => "See hermes-dotnet codex outside chat on Linux.",
            "codex-runtime" => "Runtime switching is unavailable here.",
            "hatch" or "generate-pet" => "Pet creation is unavailable here.",
            "topup" or "subscription" or "upgrade" when direct =>
                "Purchases are unavailable here. /billing and /billing plan show read-only account details.",
            "heartbeat" or "hb" or "proactive" when direct =>
                "Use /loop for a bounded task. Indefinite heartbeat scheduling is unavailable.",
            "hb" or "proactive" when connected => "Use /controls to inspect the connected owner's automation.",
            _ => null
        };
        return $"/{name} is retired. " + (hint ?? "Use /help to see commands available in this chat.");
    }

    internal static string? Alternative(string query, HelpSurface surface, bool anyMatches)
    {
        if (query.Length is 0 or > 65 || query.Any(char.IsWhiteSpace) || query.StartsWith("//", StringComparison.Ordinal))
            return null;
        var name = Key(query);
        if (Migration("/" + query.TrimStart('/'), surface) is { } hint) return hint;
        if (anyMatches || !AgentHost.ReservedBundleCommands.Contains(name)) return null;
        bool direct = surface is HelpSurface.PrivateDesktop or HelpSurface.PrivateTerminal;
        string? advice = name switch
        {
            "topic" or "start" or "mute" or "footer" or "whoami" => "Messaging commands depend on the adapter. They do not run in this chat.",
            "approve" or "deny" or "yolo" or "approvals" => "Use the individual approval prompts for reviewed actions.",
            "update" or "restart" => "This client cannot update or restart itself from chat.",
            "voice" or "wake" => "Voice setup and wake controls are unavailable here.",
            "pet" => "Pet creation is unavailable here.",
            "history" when surface == HelpSurface.PrivateDesktop => "Select a conversation in the sidebar to read it.",
            "login" when surface == HelpSurface.PrivateDesktop => "Open the Nous Portal sign-in from settings.",
            "login" when surface == HelpSurface.PrivateTerminal => "See hermes-dotnet models --portal outside chat.",
            "codex" when surface == HelpSurface.PrivateTerminal => "See hermes-dotnet codex outside chat on Linux.",
            "refine" when direct => "Use /compose to edit your own prompt before sending.",
            "learning" or "memory-graph" when direct => "Use /journey to inspect how skills have been used.",
            "config" or "profile" when surface == HelpSurface.PrivateDesktop => "Use /settings to review the local profile.",
            "profile" when surface == HelpSurface.PrivateTerminal => "Use /status to see the current profile.",
            "kanban" when surface == HelpSurface.PrivateTerminal => "See hermes-dotnet kanban outside chat.",
            "backup" when surface == HelpSurface.PrivateTerminal => "See hermes-dotnet backup outside chat.",
            "quit" or "exit" when surface == HelpSurface.PrivateDesktop => "Use the window controls to close the app.",
            _ => null
        };
        return $"/{name} is unavailable here." + (advice == null ? "" : " " + advice);
    }
}
