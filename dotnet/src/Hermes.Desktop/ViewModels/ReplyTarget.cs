using CommunityToolkit.Mvvm.ComponentModel;
using Hermes.Application;

namespace Hermes.Desktop.ViewModels;

public sealed partial class ChatItem
{
    public bool CanReply { get; init; }
    internal ReplyQuote? Reply { get; private set; }
    internal bool LoadedReply { get; private set; }
    public bool HasReply => Reply != null;
    public string? ReplyText => Reply is not { } target ? null :
        (target.Author == "assistant" ? "Hermes" : "You") + "  ·  " + target.Excerpt;

    internal void ShowReply(ReplyQuote? target)
    {
        LoadedReply = true;
        if (Reply == target) return;
        Reply = target;
        OnPropertyChanged(nameof(HasReply));
        OnPropertyChanged(nameof(ReplyText));
    }
}

public sealed partial class ChatViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReplyTarget))]
    [NotifyPropertyChangedFor(nameof(ReplyHeading))]
    [NotifyPropertyChangedFor(nameof(ReplyExcerpt))]
    internal partial ReplySelection? ReplyTarget { get; set; }
    public bool HasReplyTarget => ReplyTarget != null;
    public string ReplyHeading => ReplyTarget?.Author == "assistant" ? "Replying to Hermes" : "Replying to yourself";
    public string? ReplyExcerpt => ReplyTarget?.Excerpt;
}
