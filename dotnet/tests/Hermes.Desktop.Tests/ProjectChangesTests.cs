using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public Task DesktopDiffRequestsSeparateConsentBeforeReadingLinkedMetadata(bool approve, bool revoke) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            string project = chat.Workspace!;
            var common = Path.Combine(window.Host.Profile.Root, "primary", ".git");
            string admin = Directory.CreateDirectory(Path.Combine(common, "worktrees", "linked")).FullName;
            Directory.CreateDirectory(Path.Combine(common, "objects"));
            Directory.CreateDirectory(Path.Combine(common, "refs", "heads"));
            File.WriteAllText(Path.Combine(admin, "commondir"), "../..\n");
            File.WriteAllText(Path.Combine(admin, "HEAD"), "ref: refs/heads/test\n");
            File.WriteAllText(Path.Combine(admin, "gitdir"), Path.Combine(project, ".git") + "\n");
            File.WriteAllText(Path.Combine(project, ".git"), "gitdir: " + admin + "\n");
            File.WriteAllText(Path.Combine(project, "only-here.md"), "Use this local worktree.");
            chat.Draft = "/diff working";
            var pending = window.SendAsync();
            var sheet = await ModalAsync(window);
            Assert.Equal("Read once", sheet.Accept.Content);
            var details = Assert.Single(sheet.GetVisualDescendants().OfType<SelectableTextBlock>()).Text;
            Assert.Contains(admin, details);
            Assert.Contains(project, details);
            Assert.DoesNotContain("only-here.md", details);
            Assert.False(InspectorShows(window, "only-here.md"));
            if (revoke) window.Host.Configure(window.Host.Settings with { Access = Hermes.Application.AccessMode.Chat });
            else if (approve) Frame(sheet, "worktree-approval");
            Click(approve ? sheet.Accept : sheet.Cancel);
            await pending;
            Assert.Equal(approve && !revoke, InspectorShows(window, "only-here.md"));
            if (!approve) Assert.True(InspectorShows(window, "declined"));
            if (revoke) Assert.True(InspectorShows(window, "settings changed"));
            Assert.Empty(window.Host.Store.List());
        }, ConfigureProject);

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
