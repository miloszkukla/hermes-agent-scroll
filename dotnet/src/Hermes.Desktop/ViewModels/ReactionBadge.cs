using Hermes.Storage;

namespace Hermes.Desktop.ViewModels;

public sealed partial class ChatItem
{
    internal static readonly IReadOnlyList<(string Emoji, string Name)> QuickReactions =
        [("❤️", "Love"), ("👍", "Like"), ("👎", "Dislike"), ("😂", "Laugh"), ("‼️", "Emphasis"), ("❓", "Question")];

    internal MessageReaction? Reaction { get; private set; }
    public bool CanReact => Reaction?.CanChange == true;
    public bool HasReaction => Reaction?.Emoji != null;
    public bool ShowReaction => CanReact || HasReaction;
    public string ReactionIcon => Reaction?.Emoji ?? "☺";
    public string ReactionLabel => Reaction?.Emoji is not { } emoji ? "Add reaction" :
        (CanReact ? "Change reaction · " : "Reaction · ") + QuickReactions.First(choice => choice.Emoji == emoji).Name;

    internal void UpdateReaction(MessageReaction? reaction)
    {
        if (Reaction?.SameSnapshot(reaction) == true) return;
        bool changed = Reaction?.Emoji != reaction?.Emoji || Reaction?.CanChange != reaction?.CanChange;
        Reaction = reaction;
        if (!changed) return;
        OnPropertyChanged(nameof(CanReact));
        OnPropertyChanged(nameof(HasReaction));
        OnPropertyChanged(nameof(ShowReaction));
        OnPropertyChanged(nameof(ReactionIcon));
        OnPropertyChanged(nameof(ReactionLabel));
    }
}
