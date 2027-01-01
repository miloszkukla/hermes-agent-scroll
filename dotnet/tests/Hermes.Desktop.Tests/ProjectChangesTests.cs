using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task DesktopDiffSessionUsesRetainedFileHistoryWithoutMakingAnotherTurn() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        string original = Path.Combine(chat.Workspace!, "plan draft.md");
        File.WriteAllText(original, "First line\nRelease candidate\nLast line\n");
        await ApprovedCallAsync(window, provider, "patch",
            """{"path":"plan draft.md","old_string":"Release candidate","new_string":"Final release"}""");
        var rows = window.Host.Store.Messages(chat.Id!);
        chat.Draft = "/diff session \"plan draft.md\"";
        await window.SendAsync();
        Assert.Empty(chat.Draft);
        Assert.True(window.Inspector.IsVisible);
        Assert.True(InspectorShows(window, "-Release candidate"));
        Assert.True(InspectorShows(window, "+Final release"));
        Frame(window, "session-diff");
        var summary = Assert.Single(window.Inspector.GetVisualDescendants().OfType<CheckBox>());
        summary.IsChecked = true;
        Assert.False(InspectorShows(window, "+Final release"));
        Click(Assert.Single(WorkerControls(window, "View changes")));
        await UntilAsync(() => InspectorShows(window, "edited  plan draft.md"), "No file summary.");
        Assert.False(InspectorShows(window, "+Final release"));
        Assert.Single(window.Host.FileHistory(chat.Id!));
        Assert.Equal(rows.Count, window.Host.Store.Messages(chat.Id!).Count);
        Assert.Contains("Final release", File.ReadAllText(original));
        chat.Draft = "/diff ../forbidden";
        await window.SendAsync();
        Assert.Contains("inside this project", chat.Warning);
        Assert.Equal("/diff ../forbidden", chat.Draft);
        Assert.Equal(rows.Count, window.Host.Store.Messages(chat.Id!).Count);
    }, ConfigureProject);
}
