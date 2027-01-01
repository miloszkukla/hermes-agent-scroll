using Avalonia.Controls;
using Avalonia.Layout;
using Hermes.Application;

namespace Hermes.Desktop.Views;

internal sealed class ToolsetEditor
{
    private readonly Dictionary<Toolset, CheckBox> _switches = [];
    private readonly CheckBox _search = new() { Content = "Offer tools through search" };
    public bool ToolSearch => _search.IsChecked == true;
    public StackPanel Form { get; } = new() { Spacing = 16, Margin = new(0, 10, 0, 0) };
    public Toolset Disabled => _switches.Where(item => item.Value.IsChecked != true)
        .Aggregate(Toolset.None, (disabled, item) => disabled | item.Key);

    public ToolsetEditor(Preferences preferences)
    {
        Form.Children.Add(Ui.Label("Choose which tools this agent may offer to the model. The selected access mode, project, connection and approval rules still apply.", "muted"));
        Form.Children.Add(Ui.Row(Ui.Button("Enable all", (_, _) => SetAll(true), "outline"),
            Ui.Button("Disable all", (_, _) => SetAll(false), "outline")));
        Add(Toolset.Files, "Project files", "Search files, inspect images and propose edits.");
        Add(Toolset.Terminal, "Terminal", "Run shell commands, background jobs and optional local Python after approval.");
        Add(Toolset.Skills, "Skills", "Load guides and propose additions or changes.");
        Add(Toolset.Memory, "Memory", "Include your saved notes and propose updates.");
        Add(Toolset.History, "Chat history", "Request excerpts from previous conversations.");
        Add(Toolset.Clarify, "Questions", "Ask you to clarify choices during a turn.");
        Add(Toolset.Planning, "To-do list", "Track the current conversation’s plan.");
        Add(Toolset.Board, "Task board", "Read and update the profile’s shared Kanban board.");
        Add(Toolset.Routines, "Routines", "Create and manage scheduled prompts.");
        Add(Toolset.Delegation, "Subagents", "Assign work to additional model calls.");
        Add(Toolset.Web, "Web", "Search, extract and navigate public pages using configured services.");
        Add(Toolset.Images, "Image generation", "Request a new image from your configured image provider after approval.");
        Add(Toolset.Mcp, "MCP servers", "Use approved tools, resources and prompts from configured connections.");
        Add(Toolset.A2A, "Peer agents", "Share approved tasks with configured A2A peers.");
        Add(Toolset.Desktop, "Desktop controls", "Request a file preview, pane switch or change of appearance. You approve each action.");
        _search.IsChecked = preferences.ToolSearch;
        Form.Children.Add(_search);
        Form.Children.Add(Ui.Label("The model can look up enabled board and MCP tools instead of receiving all their schemas with every request. Approval rules still apply.", "muted"));
        Form.Children.Add(Ui.Label("Changes apply on the next turn. Existing conversations retain earlier instructions and tool results. Changing tools clears temporary checkpoints and stops background jobs.", "muted"));

        void Add(Toolset set, string title, string description)
        {
            var check = new CheckBox { Content = title, IsChecked = preferences.Allows(set) };
            _switches.Add(set, check);
            var help = Ui.Label(description, "muted");
            help.VerticalAlignment = VerticalAlignment.Center;
            Form.Children.Add(Ui.Columns(check, help, "188,*"));
        }
    }

    private void SetAll(bool enabled)
    {
        foreach (var item in _switches.Values) item.IsChecked = enabled;
    }
}
