using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class ChatView
{
    private sealed record Choice(string Name, string Description, WorkspaceReferenceSuggestion? Reference = null);
    private IReadOnlyList<Choice>? _options;
    private Choice[] _matches = [];
    private int _choice;
    private CancellationTokenSource? _referenceSearch;
    private bool _moved;

    internal static IEnumerable<(string Name, string Description)> BuiltInHelp(ChatViewModel chat) =>
        BuiltInOptions(chat).Select(option => (option.Name, option.Description));

    private static List<Choice> BuiltInOptions(ChatViewModel chat)
    {
        if (chat.Codex != null) return [new("codex", "Review ending this Codex thread")];
        List<Choice> result =
        [
            new("new", "Start a new chat with an optional title"),
            new("resume", "Browse, search or return to an existing chat"),
            new("prompt", "Open a larger editor for your next message"),
            new("model", "Choose a model"),
            new("personality", "Choose a response style for this chat"),
            new("skills", "Browse skills"),
            new("memory", "Review agent notes and preferences"),
            new("status", "Inspect this chat, its model and recorded usage"),
            new("context", "Inspect this chat’s context and remaining space"),
            new("compress", "Summarize earlier context"),
            new("branch", "Continue in a copy of this chat"),
            new("undo", "Return to the latest human prompt, or count back N turns"),
            new("rewind", "Choose an earlier prompt to edit"),
            new("cron", "View scheduled routines"),
            new("inbox", "View routine results and continue their chats"),
            new("agents", "Inspect, steer or stop a subagent in this chat"),
            new("btw", "Ask a side question without adding a chat turn"),
            new("bg", "Inspect independent jobs or start a background task"),
            new("review", "Request a separate review of recent work"),
            new("queue", "List, edit, move or add follow-ups"),
            new("steer", "Send an instruction to this active turn"),
            new("stop", "Interrupt only this active turn"),
            new("goal", "Set an objective and review the turn limit"),
            new("subgoal", "Add, remove or list success criteria"),
            new("kanban", "Open the task board"),
            new("title", "Rename this conversation"),
            new("settings", "Change local preferences"),
            new("sources", "Read web results saved in this chat"),
            new("help", "Commands and keyboard shortcuts")
        ];
        if (chat.Remote)
        {
            if (chat.NeedsRecovery) result.Add(new("discard", "Review an interrupted request with its connected owner"));
            result.Add(new("retry", "Review the last prompt before rewinding and resending"));
            result.Add(new("activity", "Follow the connected chat’s plan"));
            result.Add(new("controls", "Review goals, loops and heartbeats on the gateway"));
            result.Add(new("loop", "Review recurring checks on the gateway"));
            return result;
        }
        result.Add(new("local", "Browse, copy or inspect GGUF files and manage a local model"));
        if (!chat.RunsLocalModel && !chat.ApiManaged) result.Add(new("codex", "Manage an isolated Codex account or chat"));
        result.Add(new("usage", "Show this chat’s recorded tokens and estimated cost"));
        result.Add(new("save", "Save a reviewed Markdown, HTML or JSON transcript"));
        result.Add(new("diff", "Review working, staged or session changes"));
        result.Add(new("pause", "Pause new work for this agent, or use /pause status or /pause off"));
        if (chat.RunsLocalModel)
            return result.Where(choice => choice.Name is "new" or "resume" or "local" or "help" or "status" or "usage" or "context" or "pause" or "prompt" or "save").ToList();
        result.Add(new("browser", "Keep a public page open across private chat turns"));
        if (chat.HasBrowser)
            return result.Where(choice => MainWindow.ReaderControl("/" + choice.Name)).ToList();
        result.AddRange([
            new("verbose", "Cycle tool progress or use /verbose focus to hide tool lines"),
            new("busy", "Choose how Enter handles new text during a reply"),
            new("reasoning", "Review effort for direct messages or reset to the configured value"),
            new("fast", "Review an optional processing tier and possible charges"),
            new("live", "Share or watch the next private reply on this device"),
            new("moa", "Review one question with multiple models"),
            new("copy", "Copy a saved assistant reply to the clipboard"),
            new("paste", "Add a clipboard image to your draft"),
            new("image", "Add a workspace image file to your draft"),
            new("timestamps", "Show or hide message times"),
            new("statusbar", "Show or hide usage and context counters"),
            new("palette", "Find desktop actions by name"),
            new("version", "Show the local application version"),
            new("debug", "Show local diagnostics without uploading them"),
            new("plan", "Draft a project plan and review the Markdown before saving"),
            new("worktree", "Inspect Git worktrees or review a new checkout"),
            new("init", "Inspect a project and review new guidance for AGENTS.md"),
            new("loop", "Schedule recurring checks in this conversation"),
            new("projects", "Organize folders and browse project chats"),
            new("skin", "Customize appearance, background and chat font"),
            new("backup", "Preview a portable backup of this agent"),
            new("restore", "Restore a backup to a new agent"),
            new("hub", "Search the official Skills Hub catalog"),
            new("journey", "Explore learned skills and memories on the Star Map"),
            new("learn", "Review this conversation for useful notes or skills"),
            new("soul", "Edit the agent’s identity for new chats"),
            new("activity", "Follow the plan and manage background commands"),
            new("messaging", "Start or stop local messaging bots"),
            new("platforms", "Inspect messaging connections or manage a retry"),
            new("sethome", "Review a private Telegram destination"),
            new("handoff", "Prepare a private continuation note for Telegram"),
            new("billing", "Check the signed-in Nous balance or plan"),
            new("plugins", "Inspect installed plugin manifests"),
            new("bundles", "Organize ordered groups of skills"),
            new("curator", "Review inactive agent-created skills"),
            new("blueprint", "Browse templates for routines"),
            new("suggestions", "Review suggested routines for this profile"),
            new("autoprune", "Review the retention policy for archived chats"),
            new("webhooks", "Manage the local API and incoming webhooks"),
            new("checkpoints", "Review recent file edits"),
            new("file-history", "Compare earlier versions and save a copy"),
            new("retained", "Review file versions kept across restarts"),
            new("retain-version", "Review keeping one earlier file in this profile"),
            new("compare-retained", "Compare a retained version with the current file"),
            new("save-retained", "Review saving a retained version at a new path"),
            new("forget-retained", "Review removing one retained version"),
            new("rollback", "Review restoring a file checkpoint"),
            new("insights", "Review usage trends, tools and skills"),
            new("recall", "Search earlier chats by topic, date and speaker"),
            new("images", "Browse this agent’s generated images"),
            new("retry", "Retry the last prompt in a new branch"),
            new("split", "Show two chats side by side or keep the focused chat"),
            new("tools", "Inspect available tools or review a group change"),
            new("toolsets", "List tool groups and profile permissions"),
            new("mcp", "Check local MCP configuration without starting a server"),
            new("reload", "Recheck saved settings, skills or MCP configuration"),
            new("export", "Export to Markdown or JSON")
        ]);
        return result;
    }

    private IReadOnlyList<Choice> Options()
    {
        var chat = _chat!;
        var result = BuiltInOptions(chat);
        if (!chat.Remote && !chat.RunsLocalModel && !chat.HasBrowser && Owner.Host.Settings.Allows(Toolset.Skills))
        {
            try
            {
                foreach (var guide in Owner.Host.Library.Skills.List())
                    if (!CommandHelp.Retired("/" + guide.Name) && !result.Any(option => option.Name == guide.Name))
                        result.Add(new(guide.Name, guide.Description));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                chat.Warning = Ui.Error(ex);
            }
        }
        return result;
    }

    private void UpdateCompletions()
    {
        DismissCompletions();
        if (_chat is not { IsGroup: false, HasComposer: true, Busy: false, Submitting: false, BrowsingInput: false, HasReplyTarget: false } ||
            !Composer.IsFocused || TopLevel.GetTopLevel(this) is not MainWindow) return;
        var text = _chat.Draft;
        if (text.Length is 0 or > 100 || text[0] != '/' || text.Any(char.IsWhiteSpace))
        {
            _options = null;
            if (!_chat.Remote && !string.IsNullOrWhiteSpace(_chat.Workspace) &&
                text.Contains('@') && !text.TrimStart().StartsWith('/'))
                FindReferences(text, Composer.CaretIndex);
            return;
        }
        _options ??= Options();
        var prefix = text[1..];
        int limit = Bounds.Height < 600 ? 3 : 6;
        _matches = _options.Where(option => option.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(option => option.Name.Equals(prefix, StringComparison.OrdinalIgnoreCase))
            .Take(limit).ToArray();
        ShowChoices();
    }

    private void FindReferences(string text, int caret)
    {
        var host = Owner.Host;
        var chat = _chat!;
        var id = chat.Id;
        var workspace = chat.Workspace;
        var search = _referenceSearch = new CancellationTokenSource();
        Owner.Run(async () =>
        {
            try
            {
                await Task.Delay(130, search.Token);
                var results = await host.SuggestWorkspaceReferencesAsync(id, text, caret, workspace, search.Token);
                if (search != _referenceSearch || chat != _chat || id != chat.Id || workspace != chat.Workspace ||
                    chat.Draft != text || Composer.CaretIndex != caret || !Composer.IsFocused ||
                    TopLevel.GetTopLevel(this) is not MainWindow window || host != window.Host) return;
                _matches = results.Where(item => !text.AsSpan(item.Start, item.Length).SequenceEqual(item.Text))
                    .Take(Bounds.Height < 600 ? 3 : 6)
                    .Select(item => new Choice(item.Display, item.Kind == "file" ? "File" : "Folder", item)).ToArray();
                ShowChoices();
            }
            finally
            {
                if (_referenceSearch == search) _referenceSearch = null;
                search.Dispose();
            }
        });
    }

    private void ShowChoices()
    {
        if (_matches.Length == 0) return;
        _moved = false;
        Choices.Children.Clear();
        foreach (var match in _matches)
        {
            var button = Ui.Button("", (_, _) => Complete(match), "row");
            button.Focusable = false;
            var description = Ui.Label(match.Description, "muted");
            description.MaxLines = 1;
            description.TextTrimming = TextTrimming.CharacterEllipsis;
            var name = Ui.Label(match.Reference == null ? "/" + match.Name : match.Name, "section");
            name.MaxLines = 1;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            button.Content = Ui.Columns(name, description, match.Reference == null ? "2*,3*" : "4*,1*");
            ToolTip.SetTip(button, match.Reference?.Text ?? match.Description);
            Choices.Children.Add(button);
        }
        SelectChoice(0);
        Completions.Width = Math.Clamp(Composer.Bounds.Width, 250, 560);
        Completions.IsOpen = true;
    }

    private void SelectChoice(int index)
    {
        _choice = (index + _matches.Length) % _matches.Length;
        for (int i = 0; i < Choices.Children.Count; i++)
            Choices.Children[i].Classes.Set("selected", i == _choice);
    }

    private void Complete(Choice item)
    {
        if (_chat == null) return;
        if (item.Reference is { } entry)
        {
            var draft = _chat.Draft;
            _chat.Draft = draft[..entry.Start] + entry.Text + draft[(entry.Start + entry.Length)..];
            Composer.Focus();
            Composer.CaretIndex = entry.Start + entry.Text.Length;
            DismissCompletions();
            return;
        }
        _chat.Draft = "/" + item.Name + " ";
        Composer.Focus();
        Composer.CaretIndex = _chat.Draft.Length;
    }

    internal bool DismissCompletions()
    {
        _referenceSearch?.Cancel();
        _referenceSearch = null;
        bool open = Completions.IsOpen;
        Completions.IsOpen = false;
        return open;
    }

    private bool HandleCompletion(KeyEventArgs e)
    {
        if (!Completions.IsOpen || _matches.Length == 0 || e.KeyModifiers != KeyModifiers.None) return false;
        switch (e.Key)
        {
            case Key.Tab: Complete(_matches[_choice]); break;
            case Key.Up: _moved = true; SelectChoice(_choice - 1); break;
            case Key.Down: _moved = true; SelectChoice(_choice + 1); break;
            case Key.Enter when _matches[_choice].Reference != null && !_moved: return false;
            case Key.Enter when _chat?.Draft != "/" + _matches[_choice].Name: Complete(_matches[_choice]); break;
            default: return false;
        }
        e.Handled = true;
        return true;
    }
}
