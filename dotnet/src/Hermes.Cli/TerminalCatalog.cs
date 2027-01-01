namespace Hermes.Cli;

internal enum TerminalSurface { Private, Connected, Local }

internal sealed record TerminalCommand(string Name, string Category, string Description, string Arguments = "")
{
    internal string Label => $"{Name}   {Description}";
    internal string Help => Arguments.Length == 0 ? Label : $"{Name} {Arguments}   {Description}";
}

// The catalog supplies display and completion text only. Each terminal's dispatcher
// still checks what the operator can do when the staged command is submitted.
internal static class TerminalCatalog
{
    internal const string Help = "/help [TEXT] filters commands. /palette [TEXT] or Ctrl+P finds a command. /redraw or Ctrl+L repaints the prompt.\n" +
        "/version or /v shows the local version. /debug prints a local summary without uploading it.\n" +
        "/timestamps or /ts [on|off|status]   /statusbar or /sb [on|off|status|indicator|battery]   /skin [NAME]";

    internal static IReadOnlyList<TerminalCommand> BuiltIns(TerminalSurface surface)
    {
        var rows = new List<TerminalCommand>();
        string group = "Terminal";
        void Add(string names, string description, string arguments = "")
        {
            foreach (var name in names.Split(' ')) rows.Add(new("/" + name, group, description, arguments));
        }

        Add("help ?", "List commands or filter by text.", "[TEXT]");
        Add("palette", "Search commands and stage a selection with Ctrl+P.", "[TEXT]");
        Add("redraw", "Repaint the terminal without changing chats. Ctrl+L also works.");
        Add("timestamps ts", "Toggle local message times.", "[on|off|status]");
        Add("statusbar sb", "Control the terminal model and context bar.", "[on|off|status|indicator|battery]");
        Add("skin", "List built-in terminal colors or select a skin.", "[NAME]");
        Add("version v", "Show the local application version.");
        Add("debug", "Show local diagnostic information.");
        Add("quit exit", surface == TerminalSurface.Local ? "Stop the local server and exit." : "Leave this chat.");

        if (surface != TerminalSurface.Connected)
        {
            Add("status", "Show the current model and chat status.");
            Add("pause", "Check, pause or resume work in this profile.", "[REASON | off | status]");
            Add("draft", "Recover held input.");
        }

        group = "Conversation";
        if (surface == TerminalSurface.Local)
            Add("queue q", "Send a question while the model is idle.", "TEXT");
        else
            Add("queue q", "List, edit, move, remove or send queued messages.", "[list | add TEXT | edit N TEXT | rm N | move A B | clear | hold | drain]");
        Add("stop", "Interrupt the current turn.");
        if (surface == TerminalSurface.Local)
        {
            Add("usage", "Inspect recorded tokens for this chat.");
            Add("context ctx", "Inspect the local model’s estimated context.", "[all]");
            return rows;
        }
        Add("steer s", "Guide a running turn.", "TEXT");
        Add("new reset", "Start a new chat with an optional title.", "[TITLE]");
        Add("clear", "Clear the screen and open a new chat.");
        Add("resume continue", "Browse, search or open another conversation.", "[ID | TITLE | N | all | full | search TEXT]");
        Add("title rename", "Show or change the chat title.");
        Add("branch fork", "Branch the conversation into a separate chat.", "[--here] [NAME]");
        Add("prompt compose", "Review text from an external editor before sending.");
        Add("context ctx", "Inspect context usage and token estimates.", "[all]");
        Add("activity", "Show the current task list.");
        Add("agents tasks", "List workers and inspect their progress.", "[watch | status | tail ID | steer ID TEXT | stop ID]");
        Add("btw", "Ask a side question outside the transcript.", "QUESTION | --cancel");
        Add("bg background", "Review a background task or inspect a job.", "TEXT | --list | --show ID | --stop ID");
        Add("review", "Review the conversation in the background.");

        if (surface == TerminalSurface.Connected)
        {
            Add("controls goal subgoal loop heartbeat", "Inspect connected controls without changing them.");
            Add("discard", "Review a turn lost after the connected owner restarted.");
            return rows;
        }

        Add("live", "Share or watch the next private reply.", "share | watch | status | stop");
        Add("billing", "Read the balance or plan for this Nous sign-in.", "[plan]");
        Add("browser", "Remember approved public pages across direct text turns.", "[connect | status | disconnect]");
        Add("verbose", "Cycle tool progress or toggle focus view.", "[off | new | all | verbose | focus [on | off | status]]");
        Add("fast", "Review model speed and potential extra cost for direct prompts.", "[status | normal | fast | auto | cold | ultrafast]");
        Add("platforms", "Review messaging reconnect attempts.", "[list | pause NAME | resume NAME]");
        Add("busy", "Choose how Enter handles new text during a reply.", "[status | queue | steer | interrupt | default]");
        Add("sethome set-home", "Review a private Telegram destination for continuation notes.", "[approve ID | revoke]");
        Add("handoff", "Review or offer a private continuation note.", "[telegram | status | cancel]");
        Add("undo", "Branch before the last N prompts.", "[N]");
        Add("rewind", "Select an earlier prompt to edit in a branch.", "[N | fork N]");
        Add("retry", "Retry the last prompt in a new branch.");
        Add("pin unpin", "Change this chat’s pinned status.");
        Add("sessions list", "List recent conversations.");
        Add("history", "Show this conversation’s messages.");
        Add("search", "Find saved conversations by text.");
        Add("recall", "Find related history or review a saved exchange.");
        Add("save", "Preview a transcript export as JSON, Markdown or HTML.", "<json|md|html> [FILE] [redact]");
        Add("export", "Export conversation history.");
        Add("compact compress", "Preview or summarize older messages.", "[--preview] [here N | --keep N | FOCUS]");
        Add("usage", "Inspect recorded tokens and estimated cost for this chat.");
        Add("insights", "Review activity over time.");
        Add("copy", "Copy an assistant reply to the local clipboard.", "[NUMBER]");
        Add("paste", "Stage a local clipboard image for the next message.");
        Add("image", "Stage a static image from the selected workspace.", "PATH");
        Add("attach", "Stage a local file.");
        Add("detach", "Remove pending attachments.");
        Add("moa", "Review a question for multiple advisors and an aggregator.", "[TEXT | status | --draft | --discard]");

        group = "Workspace";
        Add("projects", "List local projects.");
        Add("project", "Select a project and optional directory.");
        Add("workspace cd", "Show or change the workspace directory.");
        Add("worktree", "Inspect or manage Git worktrees.");
        Add("plan", "Preview a project plan for a task.");
        Add("init", "Review a proposed AGENTS.md for this project.");
        Add("diff", "Inspect Git or session changes.", "[working|staged|all|session] [--stat] [PATH]");
        Add("file-history", "List versions saved during this chat.");
        Add("save-version", "Save an earlier file version at a new path.");
        Add("retain-version", "Review keeping a live version across restarts.");
        Add("retained", "List retained versions in this private chat.");
        Add("compare-retained", "Compare a retained version with the current file.");
        Add("save-retained", "Review creating a new file from a retained version.");
        Add("forget-retained", "Review removing a retained version from this profile.");
        Add("checkpoints", "List file restore points.");
        Add("checkpoint-diff", "Compare files at a checkpoint.");
        Add("rollback", "Review a checkpoint before restoring files.");

        group = "Profile";
        Add("model", "Inspect, choose or reset the chat model.", "[ID|pick|reset] [--session] [--reasoning LEVEL]");
        Add("reasoning", "Review reasoning effort for direct private turns.", "[LEVEL|status|reset] [--session]");
        Add("models", "List models.");
        Add("personality", "Check or change the reply style.");
        Add("config settings", "Inspect profile settings.");
        Add("tools", "Inspect tools or review a profile group change.", "[list | enable GROUP... | disable GROUP...]");
        Add("toolsets", "List tool groups and profile permissions.");
        Add("mcp", "Inspect MCP settings without contacting servers.");
        Add("reload", "Recheck the local skill index or MCP settings.", "[mcp | skills]");
        Add("skills", "Inspect skills and pending skill writes.");
        Add("skill", "Stage a named skill for the next message.");
        Add("bundles", "Inspect or reload skill bundles.");
        Add("plugins", "Inspect Python plugin settings without loading code.");
        Add("curator", "Review skill maintenance and archives.", "[status | dry-run | pin NAME | archive NAME | restore ID]");
        Add("autoprune", "Review automatic deletion of archived chats.");
        Add("memory", "Inspect memory and pending memory writes.");
        Add("learn", "Review possible lessons from this chat.");
        Add("journey", "Inspect learned skills and optional memories.");

        group = "Automation";
        Add("goal subgoal", "Review a goal or add success criteria.");
        Add("loop", "Review a repeating goal.");
        Add("cron routines", "List scheduled routines.");
        Add("blueprint bp", "Review a scheduled routine template.");
        Add("suggestions suggest", "Inspect or review automation suggestions.");
        Add("inbox", "Inspect completed routine runs.");
        return rows;
    }
}
