using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Core;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task LocalHistorySearchFindsAndReopensAConversationWithoutInference() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var earlier = host.CreateChat("Release checklist");
        var messages = host.Store.AppendBatch(earlier.Id, [
            new ChatMessage("user", "Is the Linux package ready?"),
            new ChatMessage("assistant", "The Linux build passed the release checks.")
        ]);
        var lookup = window.RecallAsync("Linux package");
        var sheet = await ModalAsync(window);
        await UntilAsync(() => sheet.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Open chat")) ||
            sheet.Error.IsVisible, "History results did not render.");
        Assert.False(sheet.Error.IsVisible, sheet.Error.Text);
        Assert.Contains(sheet.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == earlier.Title);
        Frame(sheet, "recall");
        Click(sheet.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Open chat")));
        await lookup;
        Assert.Equal(earlier.Id, window.CurrentChat.Id);
        Assert.Equal(2, window.CurrentChat.Items.Count);
        await window.FreshAsync();
        var link = window.RecallAsync($"@session:default/{earlier.Id} #{messages[^1].Sequence}");
        var result = await ModalAsync(window);
        await UntilAsync(() => result.GetVisualDescendants().OfType<TextBlock>().Any(label =>
            label.Text == "The Linux build passed the release checks.") || result.Error.IsVisible, "No message at the anchor.");
        Assert.False(result.Error.IsVisible, result.Error.Text);
        Click(result.Cancel);
        await link;
        Assert.Single(host.Store.List());
        Assert.Null(window.CurrentChat.Id);
    });
}
