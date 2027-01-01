using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Hermes.Application;
using Hermes.Core;
using Hermes.Gateway;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Desktop.ViewModels;

public sealed record ChatRow(string Id, string Title, DateTimeOffset Updated, bool Pinned, bool Active,
    bool Running, string? Snippet = null, bool ApiManaged = false)
{
    public string Age { get; } = ApiManaged ? "API" : FormatAge(Updated, Running);

    private static string FormatAge(DateTimeOffset updated, bool running)
    {
        var elapsed = DateTimeOffset.Now - updated;
        if (running) return "LIVE";
        if (elapsed.TotalMinutes < 1) return "NOW";
        if (elapsed.TotalHours < 1) return $"{(int)elapsed.TotalMinutes}m";
        if (elapsed.TotalDays < 1) return $"{(int)elapsed.TotalHours}h";
        return $"{(int)elapsed.TotalDays}d";
    }

    public bool HasSnippet => !string.IsNullOrWhiteSpace(Snippet);
}

public sealed partial class ChatItem : ObservableObject
{
    public ChatMessage Source { get; }
    public bool IsUser => Source.Role == "user";
    public bool IsAssistant => Source.Role == "assistant";
    public bool IsTool => Source.Role == "tool";
    public bool IsError => Source.IsError;
    public bool IsStreaming { get; }
    public bool HasActions => !IsStreaming && !IsTool;
    public string? MarkdownText => IsAssistant && !IsStreaming ? Source.Content : null;
    public bool CanBranch { get; init; } = true;
    public bool CanEdit { get; init; }
    public string? Author { get; init; }
    public bool HasAuthor => !string.IsNullOrEmpty(Author);
    public string Time => Source.Timestamp?.ToLocalTime().ToString("HH:mm") ?? "";
    public string AttachmentNames => string.Join("  ·  ", Source.Attachments?.Select(a => a.Name) ?? []);
    public bool HasAttachments => Source.Attachments?.Count > 0;
    public bool HasGeneratedImage { get; init; }
    public string ToolLabel => IsError ? $"Error · {Source.ToolName}" : Source.ToolName ?? "Tool result";
    public string Details { get; }
    [ObservableProperty] public partial string Text { get; set; }
    [ObservableProperty] public partial bool Expanded { get; set; }

    public ChatItem(ChatMessage message, bool streaming = false, string? arguments = null)
    {
        Source = message;
        IsStreaming = streaming;
        Text = message.Content;
        Details = string.IsNullOrWhiteSpace(arguments) ? message.Content : arguments + "\n\n" + message.Content;
    }
}

internal sealed record LocalQueuePermit(Preferences Settings, string? Model, string? Workspace, string? Personality, HashSet<string> Ids);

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
    public bool HasComposer => !Archived && !ApiManaged;
    internal bool DraftChecked { get; set; }
    internal string? SavedText { get; set; }
    internal string? SavedWorkspace { get; set; }
    public CancellationTokenSource? Turn { get; set; }
    public TurnSteering? Steering { get; set; }
    public Task<ChatMessage?>? FollowUp { get; set; }
    public IReadOnlyList<GatewayPending> Pending { get; set; } = [];
    public bool QueueHeld { get; set; }
    internal IReadOnlyList<QueuedInput> LocalQueue { get; set; } = [];
    internal LocalQueuePermit? QueuePermit { get; set; }
    internal Task? SavingInput { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public bool Following { get; set; } = true;

    [ObservableProperty] public partial string Title { get; set; } = "New chat";
    [ObservableProperty] public partial string Draft { get; set; } = "";
    [ObservableProperty] public partial bool Busy { get; set; }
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

    public bool HasWarning => !string.IsNullOrEmpty(Warning);
    public string Folder => string.IsNullOrWhiteSpace(Workspace) ? "Project" :
        Path.GetFileName(Workspace.TrimEnd('/', '\\')) is { Length: > 0 } name ? name : Workspace;
    public string ModelLabel => string.IsNullOrWhiteSpace(Model) ? Remote ? "Gateway" : "Choose model" : Model;
    public string Usage => $"{InputTokens:N0} in  ·  {OutputTokens:N0} out";

    partial void OnWorkspaceChanged(string? value) => OnPropertyChanged(nameof(Folder));
    partial void OnArchivedChanged(bool value) => OnPropertyChanged(nameof(HasComposer));
    partial void OnWarningChanged(string? value) => OnPropertyChanged(nameof(HasWarning));
    partial void OnModelChanged(string? value) => OnPropertyChanged(nameof(ModelLabel));

    public void AddUsage(TokenUsage usage)
    {
        InputTokens += usage.InputTokens;
        OutputTokens += usage.OutputTokens;
        OnPropertyChanged(nameof(Usage));
    }

    public void Load(IReadOnlyList<ChatMessage> messages)
    {
        _arguments.Clear();
        Items.Clear();
        _partial = null;
        Empty = true;
        foreach (var message in messages) Commit(message);
        Activity = Busy ? "Working…" : "";
    }

    public void Stream(string delta)
    {
        if (delta.Length == 0) return;
        if (_partial == null)
        {
            _partial = new ChatItem(new("assistant", ""), true);
            Items.Add(_partial);
            Empty = false;
        }
        _partial.Text += delta;
        Activity = "Responding…";
    }

    public void Commit(ChatMessage message, string? author = null)
    {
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
            Activity = "Running " + string.Join(", ", calls.Select(c => c.Name)) + "…";
            if (string.IsNullOrWhiteSpace(message.Content)) return;
        }
        if (message.Role == "tool") Activity = "Working…";
        _arguments.Remove(message.ToolCallId ?? "", out var args);
        Items.Add(new ChatItem(message, arguments: args)
        {
            Author = author, CanEdit = !Remote && message.Role == "user" && message.Sequence > 0,
            CanBranch = !IsGroup && message.Sequence > 0,
            HasGeneratedImage = !Remote && message is { Role: "tool", ToolName: "image_generate", IsError: false }
        });
        Empty = false;
    }
}
