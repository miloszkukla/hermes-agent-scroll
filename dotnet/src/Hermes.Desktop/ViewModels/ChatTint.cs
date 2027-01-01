using Avalonia.Media;
using Avalonia.Media.Immutable;
using Hermes.Storage;

namespace Hermes.Desktop.ViewModels;

internal sealed record ChatTint(ChatColor Swatch, bool Inherited)
{
    // Pinned desktop profile-color.ts swatches, hsl(index * 30, 68%, 58%).
    private static readonly IBrush[] Palette =
    [
        Brush("#DD4B4B"), Brush("#DD944B"), Brush("#DDDD4B"), Brush("#94DD4B"),
        Brush("#4BDD4B"), Brush("#4BDD94"), Brush("#4BDDDD"), Brush("#4B94DD"),
        Brush("#4B4BDD"), Brush("#944BDD"), Brush("#DD4BDD"), Brush("#DD4B94")
    ];

    private static IBrush Brush(string hex) => new ImmutableSolidColorBrush(Color.Parse(hex));
    internal IBrush Ink => Palette[(int)Swatch];
    internal string Description => Inherited ? $"Project color · {Swatch}" : $"Chat color · {Swatch}";

    internal static Dictionary<string, ChatTint> Load(SessionStore store, IEnumerable<string> ids)
    {
        var result = new Dictionary<string, ChatTint>(StringComparer.Ordinal);
        foreach (var (id, review) in store.ChatColors(ids))
            if (review.Effective is { } color) result.Add(id, new(color, review.Choice == null));
        return result;
    }
}
