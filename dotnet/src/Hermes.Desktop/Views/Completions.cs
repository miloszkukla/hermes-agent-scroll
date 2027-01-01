using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Hermes.Application;

namespace Hermes.Desktop.Views;

public sealed partial class ChatView
{
    private sealed record Choice(string Name, string Description);
    private IReadOnlyList<Choice>? _options;
    private Choice[] _matches = [];
    private int _choice;

    private IReadOnlyList<Choice> Options()
    {
        List<Choice> result =
        [
            new("new", "Start a new chat"),
            new("model", "Choose a model"),
            new("personality", "Choose a response style for this chat"),
            new("skills", "Browse skills"),
            new("memory", "Review agent notes and preferences"),
            new("status", "Show token usage"),
            new("context", "Inspect this chat’s context and remaining space"),
            new("compress", "Summarize earlier context"),
            new("branch", "Continue in a copy of this chat"),
            new("cron", "View scheduled routines"),
            new("kanban", "Open the task board"),
            new("title", "Rename this conversation"),
            new("settings", "Change local preferences"),
            new("sources", "Read web results saved in this chat"),
            new("help", "Commands and keyboard shortcuts")
        ];
        if (_chat!.Remote) return result;
        result.AddRange([
            new("projects", "Organize folders and browse project chats"),
            new("skin", "Customize appearance, background and chat font"),
            new("backup", "Preview a portable backup of this agent"),
            new("restore", "Restore a backup to a new agent"),
            new("hub", "Search the official Skills Hub catalog"),
            new("journey", "Explore learned skills and memories on the Star Map"),
            new("inbox", "View routine results and continue their chats"),
            new("learn", "Review this conversation for useful notes or skills"),
            new("soul", "Edit the agent’s identity for new chats"),
            new("activity", "Follow the plan and manage background commands"),
            new("messaging", "Start or stop local messaging bots"),
            new("webhooks", "Manage the local API and incoming webhooks"),
            new("checkpoints", "Review recent file edits"),
            new("file-history", "Compare earlier versions and save a copy"),
            new("undo", "Review undoing the latest file edit"),
            new("usage", "Show token usage by day and model"),
            new("insights", "Review usage trends, tools and skills"),
            new("recall", "Search earlier chats by topic, date and speaker"),
            new("images", "Browse this agent’s generated images"),
            new("retry", "Retry the last prompt in a new branch"),
            new("split", "Show two chats side by side or keep the focused chat"),
            new("tools", "List available agent tools"),
            new("export", "Export to Markdown or JSON")
        ]);
        if (Owner.Host.Settings.Allows(Toolset.Skills))
        {
            try
            {
                foreach (var guide in Owner.Host.Library.Skills.List())
                    if (!result.Any(option => option.Name == guide.Name))
                        result.Add(new(guide.Name, guide.Description));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                _chat.Warning = Ui.Error(ex);
            }
        }
        return result;
    }

    private void UpdateCompletions()
    {
        DismissCompletions();
        if (_chat is not { IsGroup: false, Archived: false, Busy: false } ||
            !Composer.IsFocused || TopLevel.GetTopLevel(this) is not MainWindow) return;
        var text = _chat.Draft;
        if (text.Length is 0 or > 100 || text[0] != '/' || text.Any(char.IsWhiteSpace))
        {
            _options = null;
            return;
        }
        _options ??= Options();
        var prefix = text[1..];
        int limit = Bounds.Height < 600 ? 3 : 6;
        _matches = _options.Where(option => option.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(option => option.Name.Equals(prefix, StringComparison.OrdinalIgnoreCase))
            .Take(limit).ToArray();
        if (_matches.Length == 0) return;
        Choices.Children.Clear();
        foreach (var match in _matches)
        {
            var button = Ui.Button("", (_, _) => Complete(match), "row");
            button.Focusable = false;
            var description = Ui.Label(match.Description, "muted");
            description.MaxLines = 1;
            description.TextTrimming = TextTrimming.CharacterEllipsis;
            var name = Ui.Label("/" + match.Name, "section");
            name.MaxLines = 1;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            button.Content = Ui.Columns(name, description, "2*,3*");
            ToolTip.SetTip(button, match.Description);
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
        _chat.Draft = "/" + item.Name + " ";
        Composer.Focus();
        Composer.CaretIndex = _chat.Draft.Length;
    }

    internal bool DismissCompletions()
    {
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
            case Key.Up: SelectChoice(_choice - 1); break;
            case Key.Down: SelectChoice(_choice + 1); break;
            case Key.Enter when _chat?.Draft != "/" + _matches[_choice].Name: Complete(_matches[_choice]); break;
            default: return false;
        }
        e.Handled = true;
        return true;
    }
}
