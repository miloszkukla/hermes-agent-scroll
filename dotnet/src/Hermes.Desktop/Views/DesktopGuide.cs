using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

internal sealed record GuideRow(string Name, string Group, string Detail, string Suffix = "")
{
    internal string Label => Suffix.Length == 0 ? Name : $"{Name} {Suffix}";
    internal bool Shortcut => Group is "Skills" or "Skill bundles";
    internal bool Matches(string query) => CommandHelp.Matches(Name, Group, Label + " " + Detail, query);
}

internal static class DesktopGuide
{
    internal const string Keyboard = "Keyboard shortcuts";

    internal static IReadOnlyList<GuideRow> BuiltIns(ChatViewModel chat, HelpSurface scope)
    {
        var rows = new List<GuideRow>();
        bool connected = scope == HelpSurface.ConnectedDesktop;
        if (scope != HelpSurface.History)
        {
            foreach (var (name, description) in ChatView.BuiltInHelp(chat))
            {
                if (scope == HelpSurface.Group && name is not ("new" or "resume" or "help")) continue;
                // Older clients also complete owner-specific operations. Only advertise known local
                // controls and the native owner's supported reports. Never discover capabilities here.
                if (connected && name is not ("new" or "resume" or "prompt" or "status" or "context" or "branch" or
                    "undo" or "rewind" or "agents" or "btw" or "bg" or "review" or "queue" or "steer" or "stop" or
                    "goal" or "subgoal" or "title" or "help" or "discard" or "retry" or "activity" or "controls" or "loop"))
                    continue;
                var detail = name switch
                {
                    "rollback" => "Review restoring a live file edit. Shell commands are excluded.",
                    "retain-version" => "Review keeping one earlier plaintext file in the profile database.",
                    "worktree" => "Review a locked detached checkout. Pruning is a dry run.",
                    "reload" => "Inspect local configuration without starting a server.",
                    "status" when connected => "Ask the connected owner for a session status report.",
                    "goal" or "subgoal" or "loop" when connected => "Review automation supported by the connected owner.",
                    "queue" when connected => "Inspect the connected queue. Changes depend on owner support.",
                    "help" => "Search this reference. Looking up a command never runs it.",
                    _ => description
                };
                rows.Add(new("/" + name, Category(name), detail, Usage(name, chat.HasBrowser, connected)));
            }
            if (connected)
            {
                rows.Add(new("/usage", "Conversation", "Ask the owner for token counts.", "· /cost"));
                rows.Add(new("/heartbeat", "Automation", "Review recurring checks on the connected owner.", "[status | pause | resume | clear]"));
            }
            if (scope is HelpSurface.ConnectedDesktop or HelpSurface.LocalDesktop or HelpSurface.Group)
            {
                rows.Add(new("/version", "Desktop", "Show the local application version.", "· /v"));
                rows.Add(new("/debug", "Desktop", "Show local diagnostics without uploading them."));
                rows.Add(new("/palette", "Desktop", "Open the separate command center.", "[FILTER]"));
            }
            if (scope == HelpSurface.PrivateDesktop && !chat.HasBrowser)
                rows.Add(new("/clear", "Conversation", "Open a fresh chat."));
        }
        foreach (var row in Shortcuts(scope, chat.HasBrowser)) rows.Add(row);
        return rows;
    }

    private static string Category(string name) => name switch
    {
        "help" or "palette" or "version" or "debug" or "split" or "timestamps" or "statusbar" or "skin" => "Desktop",
        "projects" or "init" or "plan" or "diff" or "worktree" or "checkpoints" or "file-history" or
            "retained" or "retain-version" or "save-retained" or "compare-retained" or "forget-retained" or "rollback" => "Workspace",
        "agents" or "bg" or "review" or "goal" or "subgoal" or "activity" or "loop" or "cron" or "blueprint" or
            "suggestions" or "kanban" or "inbox" or "controls" => "Automation",
        "tools" or "toolsets" or "mcp" or "plugins" or "skills" or "hub" or "memory" or "soul" or "journey" or
            "reload" or "learn" or "bundles" or "curator" or "browser" or "images" => "Tools and knowledge",
        "model" or "local" or "reasoning" or "personality" or "fast" or "settings" or "busy" or "backup" or "restore" or
            "autoprune" or "messaging" or "platforms" or "webhooks" or "sethome" or "handoff" or "billing" => "Profile",
        _ => "Conversation"
    };

    private static string Usage(string name, bool browsing, bool connected) => name switch
    {
        "new" => browsing ? "" : "[TITLE] · /reset",
        "resume" => browsing ? "" : "[ID | TITLE | search TEXT] · /continue",
        "title" => "[NAME] · /rename",
        "branch" => "[NAME] · /fork",
        "prompt" => "[TEXT] · /compose",
        "model" => "[ID | reset] [--session] [--reasoning LEVEL]",
        "reasoning" => "[LEVEL | reset | status] [--session]",
        "help" => "[TEXT] · /?",
        "palette" => "[FILTER]",
        "version" => browsing ? "" : "· /v",
        "context" => "[all] · /ctx",
        "compress" => "[--preview] [--keep N | FOCUS] · /compact",
        "undo" => "[N]",
        "rewind" => "[N | fork N]",
        "agents" => "· /tasks",
        "btw" => "QUESTION",
        "bg" => "[TASK] · /background",
        "review" or "learn" => "[FOCUS]",
        "queue" when connected => "[TEXT | list | edit N TEXT | rm N | move A B | clear | drain] · /q",
        "queue" => "[TEXT | list | edit N TEXT | rm N | move A B | clear | hold | drain] · /q",
        "steer" => "TEXT · /s",
        "goal" when connected => "[status | pause | resume | clear | edit TEXT]",
        "goal" => "[OBJECTIVE | resume N]",
        "subgoal" when connected => "[list | add TEXT | remove N | clear]",
        "subgoal" => "add TEXT",
        "loop" when connected => "[status | pause | resume | stop]",
        "loop" => "[INTERVAL] TASK [--times N] [--until CONDITION]",
        "cron" => "· /routines",
        "kanban" => "· /board",
        "save" => "<json | md | html> [FILE] [redact]",
        "diff" => "[working | staged | all | session] [--stat] [PATH]",
        "pause" => "[REASON | off | status]",
        "browser" => "[connect | disconnect | status]",
        "verbose" => "[off | new | all | verbose | focus]",
        "busy" => "[status | queue | steer | interrupt | default]",
        "fast" => "[normal | fast | auto | cold | ultrafast | status]",
        "live" => "[share | watch | status | stop]",
        "moa" => "[QUESTION]",
        "copy" => "[NUMBER]",
        "image" => "PATH",
        "timestamps" => "[on | off | status] · /ts",
        "statusbar" => "[on | off | status] · /sb",
        "plan" => "[TASK]",
        "worktree" => "[list | audit ID | new NAME | prune --dry-run]",
        "init" => "[NOTES]",
        "skin" => "[NAME] · /theme",
        "journey" => "· /starmap · /memory-graph",
        "activity" when !connected => "· /processes",
        "sethome" => "· /set-home",
        "handoff" => "[telegram]",
        "billing" => "[plan]",
        "bundles" => "· /bundle",
        "blueprint" => "· /bp",
        "suggestions" => "· /suggest",
        "webhooks" => "· /api",
        "file-history" => "[PATH]",
        "retain-version" => "CHECKPOINT_ID PATH",
        "compare-retained" or "forget-retained" => "ID",
        "save-retained" => "ID --as NEW_PATH",
        "rollback" => "[ID | N]",
        "recall" => "[QUERY]",
        "tools" => "[list | enable GROUP... | disable GROUP...]",
        "mcp" => "[list | status]",
        "skills" or "memory" => "[pending | diff ID | approve ID | reject ID]",
        "reload" => "[mcp | skills] · /reload-mcp · /reload-skills",
        "export" => "[json]",
        _ => ""
    };

    private static IEnumerable<GuideRow> Shortcuts(HelpSurface scope, bool browsing)
    {
        yield return new("Ctrl+K", Keyboard, "Open the command center.");
        yield return new("Ctrl+N or Alt+N", Keyboard, "Start a new chat.");
        yield return new("Ctrl+Tab · Ctrl+Shift+Tab", Keyboard, "Move to the next or previous chat tab.");
        yield return new("Ctrl+W", Keyboard, "Close this tab.");
        yield return new("Ctrl+Shift+S", Keyboard, "Split chats or keep the focused chat.");
        yield return new("Ctrl+B", Keyboard, "Toggle the conversation list.");
        yield return new("Ctrl++ · Ctrl+- · Ctrl+0", Keyboard, "Increase, decrease or reset the chat text size.");
        yield return new("Ctrl+Shift+F", Keyboard, "Search conversation history.");
        yield return new("Ctrl+F", Keyboard, "Find text in this chat.");
        yield return new("Ctrl+,", Keyboard, "Open settings.");
        if (scope == HelpSurface.History) yield break;
        yield return new("Ctrl+L", Keyboard, "Focus the composer.");
        yield return new("Shift+Enter · Ctrl+Enter", Keyboard, "Add a line break or send a message.");
        yield return new("Escape", Keyboard, "Return to the draft, close a panel or stop a reply.");
        if (scope == HelpSurface.Group || browsing) yield break;
        yield return new("Ctrl+E", Keyboard, "Compose a prompt.");
        if (scope == HelpSurface.LocalDesktop) yield break;
        yield return new("Ctrl+G", Keyboard, "Steer an active turn.");
        yield return new("Esc Esc", Keyboard, "Choose an earlier prompt.");
        if (scope != HelpSurface.PrivateDesktop) yield break;
        yield return new("Ctrl+Shift+T", Keyboard, "Reopen a closed private tab outside editors.");
        yield return new("Ctrl+Z", Keyboard, "Undo the last archive outside editors.");
        yield return new("Ctrl+Shift+H", Keyboard, "Recall earlier conversations.");
        yield return new("Ctrl+O", Keyboard, "Choose a project.");
        yield return new("Ctrl+Shift+V", Keyboard, "Attach a clipboard image.");
        yield return new("Up · Down · Alt+Up", Keyboard, "Browse sent text in an empty composer or over a draft.");
    }
}
