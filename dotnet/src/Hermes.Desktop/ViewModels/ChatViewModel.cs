using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Gateway;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Desktop.ViewModels;

public sealed record ChatRow(string Id, string Title, DateTimeOffset Updated, bool Pinned, bool Active,
    bool Running, string? Snippet = null, bool ApiManaged = false, bool Unread = false)
{
    internal long? UnreadSequence { get; init; }
    internal ChatTint? Tint { get; init; }
    public bool HasColor => Tint != null;
    public Avalonia.Media.IBrush? ColorBrush => Tint?.Ink;
    public string Tooltip => Tint == null ? Title : $"{Title} · {Tint.Description}";
    public string AccessibleName => $"{Tooltip} · {Activity} · {Age}";
    public string Age { get; } = ApiManaged ? "API" : Unread && !Running ? "NEW" : FormatAge(Updated, Running);

    private static string FormatAge(DateTimeOffset updated, bool running)
    {
        var elapsed = DateTimeOffset.Now - updated;
        if (running) return "LIVE";
        if (elapsed.TotalMinutes < 1) return "<1m";
        if (elapsed.TotalHours < 1) return $"{(int)elapsed.TotalMinutes}m";
        if (elapsed.TotalDays < 1) return $"{(int)elapsed.TotalHours}h";
        return $"{(int)elapsed.TotalDays}d";
    }

    public bool HasSnippet => !string.IsNullOrWhiteSpace(Snippet);
    public string LastChanged => Updated == default ? "" : $"Updated {Updated.ToLocalTime():g}";
    public string Activity => (Pinned ? "Pinned · " : "") + (ApiManaged ? "Shared with API clients" :
        Running ? "Working" : Unread ? "New messages" : Active ? "Current chat" : "Saved chat");
}

public sealed partial class ChatItem : ObservableObject
{
    public ChatMessage Source { get; }
    public bool IsUser => Source.Role == "user";
    [ObservableProperty] public partial bool Interrupted { get; set; }
    public bool IsAutomaticPrompt => IsUser && StandingGoalPrompt.IsAutomatic(Source.Content);
    public bool HasWorkspaceContext => IsUser && !IsAutomaticPrompt && AttachedContext.IsExpanded(Source.Content) &&
        WorkspaceReferences.HasReferences(AttachedContext.Original(Source.Content));
    public string UserText => HasWorkspaceContext && !Expanded ? AttachedContext.Original(Source.Content) : Text;
    public bool ShowUserContent => !IsAutomaticPrompt || Expanded;
    public string AutomaticPromptLabel => Source.Content.StartsWith(StandingGoalPrompt.Wakeup, StringComparison.Ordinal)
        ? "Recurring check" : Source.Content.StartsWith(StandingGoalPrompt.Start, StringComparison.Ordinal)
        ? "Goal started" : Source.Content.StartsWith(StandingGoalPrompt.Recovery, StringComparison.Ordinal)
            ? "Goal resumed" : "Goal continued";
    public bool IsAssistant => Source.Role == "assistant";
    public bool IsTool => Source.Role == "tool";
    public bool IsError => Source.IsError;
    public bool IsStreaming { get; }
    public bool HasActions => !IsStreaming && !IsTool && !Preview;
    public bool Preview { get; init; }
    public bool CanLoadFull { get; init; }
    public string? MarkdownText => IsAssistant && !IsStreaming ? Source.Content : null;
    public bool CanBranch { get; init; } = true;
    public bool CanSpeak { get; init; } = true;
    public bool CanEdit { get; init; }
    public string? Author { get; init; }
    public bool HasAuthor => !string.IsNullOrEmpty(Author);
    public string Time => DisplayPreferences.MessageTime(Source.Timestamp).Trim('[', ']');
    public string AttachmentNames => string.Join("  ·  ", Source.Attachments?.Select(a => a.Name) ?? []);
    public bool HasAttachments => Source.Attachments?.Count > 0;
    public bool HasGeneratedImage { get; init; }
    public string ToolLabel => ProgressLabel ?? (IsError ? $"Error · {Source.ToolName}" : Source.ToolName ?? "Tool result");
    public string Details { get; private set; }
    [ObservableProperty] public partial string Text { get; set; }
    [ObservableProperty] public partial bool Expanded { get; set; }
    partial void OnExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowUserContent));
        OnPropertyChanged(nameof(UserText));
    }

    public ChatItem(ChatMessage message, bool streaming = false, string? arguments = null)
    {
        Source = message;
        IsStreaming = streaming;
        Text = message.Content;
        Details = string.IsNullOrWhiteSpace(arguments) ? message.Content : arguments + "\n\n" + message.Content;
    }

    internal void IncludeArguments(string arguments)
    {
        if (!IsTool || Details != Source.Content || string.IsNullOrWhiteSpace(arguments)) return;
        Details = arguments + "\n\n" + Source.Content;
        OnPropertyChanged(nameof(Details));
    }
}

internal sealed record LocalQueuePermit(Preferences Settings, string? Model, string? Workspace, string? Personality, List<string> Ids);

public sealed partial class ChatViewModel : ObservableObject
{
    private readonly Dictionary<string, string> _arguments = [];
    private ChatItem? _partial;
    public ObservableCollection<ChatItem> Items { get; } = [];
    public ObservableCollection<ChatAttachment> Files { get; } = [];

    public string? Id { get; set; }
    public string? RoomId { get; init; }
    public bool IsGroup => RoomId != null;
    public bool Remote { get; init; }
    public bool ApiManaged { get; init; }
    public bool HasComposer => !Archived && !ApiManaged && !Removed;
    [ObservableProperty] public partial LocalModelSession? LocalModel { get; set; }
    [ObservableProperty] public partial ICodexChat? Codex { get; set; }
    // Both local processes own their own conversation and accept direct text only.
    public bool RunsLocalModel => LocalModel != null || Codex != null;
    public bool ShowComposerTools => !IsGroup && !RunsLocalModel;
    public string StopModelLabel => Codex != null ? "End Codex chat" : "Stop model";
    public string LocalModelDetail => Codex != null ? "Codex  ·  Text only  ·  Tools off" : LocalModel is { } model
        ? $"CPU  ·  {model.ContextLength:N0} context  ·  Text only" : "";
    partial void OnCodexChanged(ICodexChat? value)
    {
        OnPropertyChanged(nameof(StopModelLabel));
        OnLocalModelChanged(LocalModel);
    }
    partial void OnLocalModelChanged(LocalModelSession? value)
    {
        OnPropertyChanged(nameof(RunsLocalModel));
        OnPropertyChanged(nameof(ShowComposerTools));
        OnPropertyChanged(nameof(LocalModelDetail));
    }
    public string DraftAction => Removed ? "Recover draft" : "Compare drafts";
    internal long LastSequence { get; private set; }
    internal long WorkerVersion { get; set; }
    internal long? RemoteGeneration { get; set; }
    internal (long Local, long External)? StoreMarker { get; set; }
    internal bool DraftChecked { get; set; }
    internal string? SavedText { get; set; }
    internal string? SavedWorkspace { get; set; }
    public CancellationTokenSource? Turn { get; set; }
    public TurnSteering? Steering { get; set; }
    internal BusyInputTurn? BusyInput { get; set; }
    internal bool PastedInput { get; set; }
    internal bool BusyDraft { get; set; }

    partial void OnDraftChanged(string value)
    {
        if (BrowsingInput) ClearInputHistory();
        else OnPropertyChanged(nameof(EditorText));
        if (value.Length == 0) BusyDraft = PastedInput = false;
        else if (BusyInput != null) BusyDraft = true;
    }
    public Task<ChatMessage?>? FollowUp { get; set; }
    public IReadOnlyList<GatewayPending> Pending { get; set; } = [];
    internal (GatewayClient Owner, GatewayDiscardReview Review)? UnconfirmedDiscard { get; set; }
    internal bool NeedsRecovery => Remote && !IsGroup &&
        (UnconfirmedDiscard != null || Pending.Any(row => row.Status == "unknown"));
    internal GatewayTodoState? RemotePlan { get; set; }
    public bool QueueHeld { get; set; }
    internal IReadOnlyList<QueuedInput> LocalQueue { get; set; } = [];
    internal LocalQueuePermit? QueuePermit { get; set; }
    internal Task? SavingInput { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public bool Following { get; set; } = true;

    [ObservableProperty] public partial string Title { get; set; } = "New chat";
    [ObservableProperty] public partial string Draft { get; set; } = "";
    [ObservableProperty] public partial bool DraftConflict { get; set; }
    [ObservableProperty] public partial bool Removed { get; set; }
    [ObservableProperty] public partial bool WorkingElsewhere { get; set; }
    [ObservableProperty] public partial string? LiveStatus { get; set; }
    [ObservableProperty] public partial string? LiveText { get; set; }
    private BrowserConnection? _browser;
    internal BrowserConnection? Browser
    {
        get => _browser;
        set
        {
            if (ReferenceEquals(_browser, value)) return;
            _browser?.Dispose();
            _browser = value;
            OnPropertyChanged(nameof(HasBrowser));
            UpdateReaderLabel();
        }
    }
    public bool HasBrowser => Browser != null;
    public string BrowserLabel => Browser?.Status ?? "";
    internal void UpdateReaderLabel() => OnPropertyChanged(nameof(BrowserLabel));
    [ObservableProperty] public partial FastSelection? Fast { get; set; }
    [ObservableProperty] public partial ReasoningSelection? Reasoning { get; set; }
    public bool HasReasoning => Reasoning != null;
    public string ReasoningLabel => Reasoning == null ? "" : $"Direct reasoning  ·  {Reasoning.Effort}  ·  {Reasoning.Model}";
    partial void OnReasoningChanged(ReasoningSelection? value)
    {
        OnPropertyChanged(nameof(HasReasoning));
        OnPropertyChanged(nameof(ReasoningLabel));
    }
    public bool HasFast => Fast != null;
    public string FastLabel => Fast == null ? "" : "Direct turns  ·  " + Fast.Summary;
    partial void OnFastChanged(FastSelection? value)
    {
        OnPropertyChanged(nameof(HasFast));
        OnPropertyChanged(nameof(FastLabel));
    }
    public bool HasLiveStatus => LiveStatus != null;
    public bool HasLiveText => !string.IsNullOrEmpty(LiveText);
    partial void OnLiveStatusChanged(string? value) => OnPropertyChanged(nameof(HasLiveStatus));
    partial void OnLiveTextChanged(string? value) => OnPropertyChanged(nameof(HasLiveText));
    [ObservableProperty] public partial bool NeedsProviderReview { get; set; }
    [ObservableProperty] public partial SessionGoal? Goal { get; set; }
    [ObservableProperty] public partial SessionLoop? Loop { get; set; }
    [ObservableProperty] public partial bool Busy { get; set; }
    [ObservableProperty] public partial string? WorkerLabel { get; set; }
    [ObservableProperty] public partial string? BackgroundLabel { get; set; }
    public bool HasBackground => BackgroundLabel != null;
    partial void OnBackgroundLabelChanged(string? value) => OnPropertyChanged(nameof(HasBackground));
    public bool HasWorkers => WorkerLabel != null;
    partial void OnWorkerLabelChanged(string? value) => OnPropertyChanged(nameof(HasWorkers));
    partial void OnBusyChanged(bool value)
    {
        if (!value) WorkerLabel = null;
        // Keep a closed turn's identity between queued replies, so text
        // started in that gap also requires a fresh decision.
        if (!value) BusyInput = null;
    }
    [ObservableProperty] public partial bool CanPost { get; set; } = true;
    [ObservableProperty] public partial bool CanStop { get; set; } = true;
    [ObservableProperty] public partial bool CanSteer { get; set; }
    [ObservableProperty] public partial bool Submitting { get; set; }
    [ObservableProperty] public partial string? QueueLabel { get; set; }
    [ObservableProperty] public partial string Members { get; set; } = "";
    [ObservableProperty] public partial bool Empty { get; set; } = true;
    [ObservableProperty] public partial bool Archived { get; set; }
    [ObservableProperty] public partial string Activity { get; set; } = "";
    [ObservableProperty] public partial string? Workspace { get; set; }
    [ObservableProperty] public partial string? Model { get; set; }
    [ObservableProperty] public partial string? Warning { get; set; }
    [ObservableProperty] public partial bool IsNotice { get; private set; }

    public bool HasWarning => !string.IsNullOrEmpty(Warning);
    public bool HasGoal => Goal != null;
    public string GoalStatusLine => Goal is { } goal
        ? $"Goal  ·  {(goal.Status == GoalStatus.Done ? "Model assessed complete" : goal.Status.ToString())}  ·  {goal.TurnsUsed}/{goal.MaxTurns} turns" : "";
    public string GoalSummary => Goal?.Objective.ReplaceLineEndings(" ") ?? "";
    public bool HasLoop => Loop != null;
    public string LoopStatusLine => Loop is { } loop
        ? $"Loop  ·  {LoopState(loop)}  ·  {loop.TicksUsed}/{loop.MaxTicks} checks" : "";
    private static string LoopState(SessionLoop loop) => loop.Status != LoopStatus.Done ? loop.Status.ToString() :
        loop.Until == null ? "Agent requested stop" : "Model assessed condition met";
    public string LoopSummary => Loop?.Prompt.ReplaceLineEndings(" ") ?? "";
    public string Folder => string.IsNullOrWhiteSpace(Workspace) ? "Project" :
        Path.GetFileName(Workspace.TrimEnd('/', '\\')) is { Length: > 0 } name ? name : Workspace;
    public string ModelLabel => NeedsProviderReview ? "Review provider" :
        string.IsNullOrWhiteSpace(Model) ? Remote ? "Gateway" : "Choose model" : Model;
    public string Usage => $"{InputTokens:N0} in  ·  {OutputTokens:N0} out";

    partial void OnWorkspaceChanged(string? value)
    {
        Browser = null;
        Fast = null;
        Reasoning = null;
        OnPropertyChanged(nameof(Folder));
    }
    partial void OnArchivedChanged(bool value)
    {
        if (value) Browser = null;
        if (value) Fast = null;
        if (value) Reasoning = null;
        OnPropertyChanged(nameof(HasComposer));
    }
    partial void OnRemovedChanged(bool value)
    {
        if (value) Browser = null;
        NavigationChanged();
        OnPropertyChanged(nameof(HasComposer));
        OnPropertyChanged(nameof(DraftAction));
    }
    partial void OnWarningChanged(string? value)
    {
        IsNotice = false;
        OnPropertyChanged(nameof(HasWarning));
    }

    internal void ShowNotice(string? message)
    {
        Warning = message;
        IsNotice = HasWarning;
    }
    partial void OnModelChanged(string? value)
    {
        Browser = null;
        Fast = null;
        Reasoning = null;
        OnPropertyChanged(nameof(ModelLabel));
    }
    partial void OnNeedsProviderReviewChanged(bool value)
    {
        if (value) Browser = null;
        if (value) Fast = null;
        if (value) Reasoning = null;
        OnPropertyChanged(nameof(ModelLabel));
    }
    partial void OnGoalChanged(SessionGoal? value)
    {
        OnPropertyChanged(nameof(HasGoal));
        OnPropertyChanged(nameof(GoalStatusLine));
        OnPropertyChanged(nameof(GoalSummary));
    }
    partial void OnLoopChanged(SessionLoop? value)
    {
        OnPropertyChanged(nameof(HasLoop));
        OnPropertyChanged(nameof(LoopStatusLine));
        OnPropertyChanged(nameof(LoopSummary));
    }

    internal void UpdateUsage(long input, long output)
    {
        if (input == InputTokens && output == OutputTokens) return;
        InputTokens = input;
        OutputTokens = output;
        OnPropertyChanged(nameof(Usage));
    }

    public void AddUsage(TokenUsage usage) =>
        UpdateUsage(InputTokens + usage.InputTokens, OutputTokens + usage.OutputTokens);

    public void Load(IReadOnlyList<ChatMessage> messages, IReadOnlySet<long>? previews = null,
        IReadOnlyDictionary<string, string>? leading = null)
    {
        _arguments.Clear();
        _previousTool = null;
        _stepStart = null;
        if (leading != null)
            foreach (var (id, value) in leading) _arguments[id] = value;
        Items.Clear();
        _partial = null;
        Empty = true;
        LastSequence = 0;
        foreach (var message in messages) Commit(message, preview: previews?.Contains(message.Sequence) == true);
        Activity = Busy ? "Working…" : "";
    }

    public void Stream(string delta)
    {
        if (delta.Length == 0 || Progress.Mode == ToolProgressMode.Off) return;
        if (_partial == null)
        {
            _partial = new ChatItem(new("assistant", ""), true);
            Items.Add(_partial);
            Empty = false;
        }
        _partial.Text += delta;
        Activity = "Responding…";
    }

    public void Commit(ChatMessage message, string? author = null, bool preview = false)
    {
        LastSequence = Math.Max(LastSequence, message.Sequence);
        if (message.Role is "system" or "developer") return;
        if (_partial != null)
        {
            Items.Remove(_partial);
            _partial = null;
        }
        if (message.ToolCalls is { Count: > 0 } calls)
        {
            foreach (var call in calls)
                _arguments[call.Id] = call.Arguments;
            _stepStart = message.Timestamp;
            Activity = Progress.Mode == ToolProgressMode.Off ? "Working…" :
                "Running " + string.Join(", ", calls.Select(c => PrivateProgress ? ToolProgressDisplay.Name(c.Name) : c.Name)) + "…";
            if (string.IsNullOrWhiteSpace(message.Content)) return;
        }
        if (message.Role == "tool") Activity = "Working…";
        _arguments.Remove(message.ToolCallId ?? "", out var args);
        var item = CreateItem(message, args, preview, author);
        if (item.IsTool)
        {
            if (message.Timestamp - _stepStart is { } elapsed && elapsed >= TimeSpan.Zero)
                item.ToolMilliseconds = (long)elapsed.TotalMilliseconds;
            _stepStart = message.Timestamp;
        }
        else if (message.ToolCalls is not { Count: > 0 }) _stepStart = null;
        Present(item);
        Items.Add(item);
        Empty = false;
    }

    private ChatItem CreateItem(ChatMessage message, string? args, bool preview, string? author = null) =>
        new(message, arguments: args)
        {
            Preview = preview, CanLoadFull = preview && !Remote && message.Sequence > 0,
            Author = author, CanEdit = !preview && !Remote && HasComposer && !RunsLocalModel && message.Role == "user" && message.Sequence > 0 && !StandingGoalPrompt.IsAutomatic(message.Content),
            CanBranch = Codex == null && !preview && !IsGroup && message.Sequence > 0,
            CanSpeak = Codex == null,
            CanReply = !preview && !Remote && !IsGroup && HasComposer && !RunsLocalModel && AgentHost.CanQuote(message),
            HasGeneratedImage = !preview && !Remote && message is { Role: "tool", ToolName: "image_generate", IsError: false }
        };
}
