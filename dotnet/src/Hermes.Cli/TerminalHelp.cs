using Hermes.Application;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string IdleCommandHint = "Use that command at the idle prompt. /stop interrupts this reply.";

    private static bool IdleKey(TerminalInput input) => input.Key is ConsoleKey.P or ConsoleKey.L &&
        input.Modifiers.HasFlag(ConsoleModifiers.Control);

    private static bool IdleCommand(string command) => command is "/palette" or "/redraw" or "/help" or "/?" or
        "/version" or "/v" or "/debug" or "/moa" or "/worktree" or "/discard" || DisplayCommand(command);

    private IReadOnlyList<TerminalCommand> PaletteEntries(TerminalSurface surface)
    {
        var builtIns = TerminalCatalog.BuiltIns(surface);
        if (surface != TerminalSurface.Private || !PrivateWriteTerminal || !_host.Settings.Allows(Toolset.Skills))
            return builtIns;

        var rows = builtIns.ToList();
        var names = rows.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        names.UnionWith(["/battery", "/indicator"]);
        var secrets = TerminalSecrets();
        try
        {
            var bundles = _host.Bundles.List();
            SetBundleShortcuts(bundles);
            foreach (var item in bundles)
                Add(item.Slug, "Skill bundles", item.Description);
            foreach (var skill in _host.Library.Skills.List().OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
                if (!_seenBundles.Contains(skill.Name.Replace('_', '-')))
                    Add(skill.Name, "Skills", skill.Description);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            // A missing or unreadable local library should not hide built-in help.
        }
        return rows;

        void Add(string name, string category, string description)
        {
            if (!TerminalText.ValidId(name) || TerminalText.Visible(_host.RedactCredentials(name), secrets, 128) != name ||
                !names.Add("/" + name))
                return;
            rows.Add(new("/" + name, category, TerminalText.Visible(_host.RedactCredentials(description), secrets, 200)));
        }
    }

    private bool TerminalNavigation(TerminalSurface surface, string command, string argument)
    {
        if (DisplayCommand(command))
        {
            ChangeDisplay(surface, command, argument);
            return true;
        }
        if (command is "/version" or "/v" or "/debug")
        {
            if (argument.Length != 0) diagnostics.WriteLine("Use /version or /debug without arguments. Upload is unavailable.");
            else output.WriteLine(command == "/debug"
                ? HermesDiagnostics.Summary(surface == TerminalSurface.Connected ? null : _host.Settings)
                : HermesDiagnostics.VersionDetails);
            return true;
        }
        if (command == "/redraw")
        {
            if (argument.Length != 0) diagnostics.WriteLine("Use /redraw without arguments.");
            else if (_editor == null) diagnostics.WriteLine("Redraw requires an interactive terminal editor.");
            else _editor.Redraw();
            return true;
        }

        bool palette = command == "/palette";
        if (!palette && (command is not ("/help" or "/?") || argument.Length == 0)) return false;
        if (argument.Length > TerminalPalette.Limit || argument.Any(char.IsControl) || !TerminalText.ValidNote(argument))
        {
            diagnostics.WriteLine("Enter a single search phrase of up to 128 characters.");
            return true;
        }

        if (palette && _editor != null)
        {
            _editor.PaletteRequest = argument;
            return true;
        }
        var entries = PaletteEntries(surface);
        bool skills = !palette && argument.ToLowerInvariant() is "skills" or "skill";
        IEnumerable<TerminalCommand> matches = palette ? TerminalPalette.Search(entries, argument) :
            skills ? entries.Where(row => row.Category == "Skills") :
            entries.Where(row => row.Help.Contains(argument, StringComparison.OrdinalIgnoreCase));

        if (palette) diagnostics.WriteLine("The picker needs an interactive editor. Type one of these commands manually.");
        var groups = matches.GroupBy(row => row.Category).ToArray();
        if (groups.Length == 0)
            output.WriteLine(skills ? "No skill shortcuts are available here." : "No matching commands. Try /help.");
        foreach (var group in groups)
        {
            output.WriteLine(group.Key);
            foreach (var entry in group) output.WriteLine("  " + entry.Help);
        }
        return true;
    }
}
