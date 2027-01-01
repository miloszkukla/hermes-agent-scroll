using CommunityToolkit.Mvvm.ComponentModel;
using Hermes.Application;

namespace Hermes.Desktop.ViewModels;

public sealed partial class ChatItem
{
    [ObservableProperty] public partial bool ProgressVisible { get; set; } = true;
    internal long? ToolMilliseconds { get; set; }
    internal string? ProgressLabel { get; private set; }
    public bool ShowRow => ProgressVisible || IsTool && (HasGeneratedImage || HasAttachments);

    partial void OnProgressVisibleChanged(bool value)
    {
        if (!value) Expanded = false;
        OnPropertyChanged(nameof(ShowRow));
    }

    internal void PresentTool(bool show, bool verbose)
    {
        ProgressVisible = show;
        string label = verbose ? ToolProgressDisplay.Result(Source.ToolName, IsError, ToolMilliseconds) :
            (IsError ? "Error · " : "") + ToolProgressDisplay.Name(Source.ToolName);
        if (ProgressLabel == label) return;
        ProgressLabel = label;
        OnPropertyChanged(nameof(ToolLabel));
    }
}

public sealed partial class ChatViewModel
{
    private string? _previousTool;
    private DateTimeOffset? _stepStart;
    internal ToolProgressDisplay Progress { get; private set; } = new();
    private bool PrivateProgress => !Remote && !ApiManaged && !IsGroup && !RunsLocalModel;
    public string ActivityLabel => !PrivateProgress ? Activity :
        $"{Activity}  ·  {(Progress.Focus ? "Focus" : "Tools " + Progress.Mode.ToString().ToLowerInvariant())}";
    partial void OnActivityChanged(string value) => OnPropertyChanged(nameof(ActivityLabel));
    [ObservableProperty] public partial string? FocusLabel { get; set; }
    public bool ShowFocus => FocusLabel != null;
    partial void OnFocusLabelChanged(string? value) => OnPropertyChanged(nameof(ShowFocus));

    internal void FocusSummary(int hidden = 0)
    {
        FocusLabel = !Progress.Focus ? null : ToolProgressDisplay.HiddenSummary(hidden) is { } summary
            ? "Focus · " + summary : "Focus · /verbose focus off to leave";
    }

    internal void SetProgress(ToolProgressDisplay display)
    {
        if (!PrivateProgress || Progress == display) return;
        Progress = display;
        OnPropertyChanged(nameof(ActivityLabel));
        FocusSummary();
        ReapplyProgress();
        _reading?.SetProgress(display);
    }

    // Keep every durable row, cursor and action in its original position, including hidden receipts.
    private void ReapplyProgress()
    {
        if (!PrivateProgress) return;
        _previousTool = null;
        foreach (var item in Items) Present(item);
    }

    private void Present(ChatItem item)
    {
        if (!PrivateProgress) return;
        if (item.IsUser) _previousTool = null;
        if (item.IsTool)
        {
            string? name = item.Source.ToolName;
            item.PresentTool(!Progress.Focus && Progress.WouldShow(name, _previousTool),
                Progress.Mode == ToolProgressMode.Verbose);
            _previousTool = name;
        }
        else if (item.IsAssistant && !item.IsError && item.Source.ToolCalls is { Count: > 0 })
            item.ProgressVisible = Progress.Mode != ToolProgressMode.Off;
    }
}
