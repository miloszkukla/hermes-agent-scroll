using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Desktop.Views;
using Hermes.Storage;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task ProjectLibraryGroupsSearchWithoutRebindingExistingChats() => WithWindowAsync(async (window, _) =>
    {
        string main = Path.Combine(window.Host.Profile.Root, "app");
        string docs = Path.Combine(window.Host.Profile.Root, "guide");
        window.Host.Store.CreateProject("Ship desktop", [new(main), new(docs)], "App and documentation");
        var first = window.Host.CreateChat("Ship code", main);
        window.Host.CreateChat("Ship docs", Path.Combine(docs, "markdown"));
        var outside = window.Host.CreateChat("Outside", main + "-other");
        await window.OpenAsync(outside.Id);
        var library = window.ProjectsAsync();
        var sheet = await ModalAsync(window);
        Frame(sheet, "projects-library");
        Click(ButtonNamed(sheet, "Browse chats"));
        await library;
        await UntilAsync(() => window.ListTitle.Text?.Contains("Ship desktop") == true,
            "The named project filter did not take effect.");
        Assert.Contains("Ship desktop", window.ListTitle.Text);
        Assert.Equal(2, window.Recent.ItemCount);
        Assert.Equal(outside.Id, window.CurrentChat.Id);
        Assert.Equal(outside.Workspace, window.CurrentChat.Workspace);
        window.Query.Text = "Ship code";
        await UntilAsync(() => window.Recent.ItemCount == 1, "Project search did not narrow the list.");
        await window.OpenAsync(first.Id);
        Assert.Equal(main, window.CurrentChat.Workspace);
        var filter = window.FilterProjectsAsync();
        var choose = await ModalAsync(window);
        var list = Assert.Single(choose.Form.Children.OfType<ListBox>());
        list.SelectedItem = "All projects";
        Click(choose.Accept);
        await filter;
        Assert.DoesNotContain("Ship desktop", window.ListTitle.Text);
        Assert.Equal(main, window.CurrentChat.Workspace);
    });

    [AvaloniaFact]
    public Task ProjectLibraryCreatesAddsRenamesAndRestoresWithoutRemovingFiles() => WithWindowAsync(async (window, _) =>
    {
        var store = window.Host.Store;
        var path = Directory.CreateDirectory(Path.Combine(window.Host.Profile.Root, "forest")).FullName;
        var file = Path.Combine(path, "trees.md");
        File.WriteAllText(file, "Acacia");
        window.CurrentChat.Draft = "/projects";
        var library = window.SendAsync();
        var sheet = await ModalAsync(window);
        Click(ButtonNamed(sheet, "New project"));
        var create = await ChildEditorAsync(sheet, "New project");
        var editors = create.Form.GetVisualDescendants().OfType<TextBox>().ToList();
        editors[0].Text = "Botany";
        editors[1].Text = "Outdoor field notes";
        Click(create.Accept);
        await UntilAsync(() => store.ListProjects().Count == 1, "Could not create project.");
        Click(ButtonNamed(sheet, "Manage"));
        Click(ButtonNamed(sheet, "Add folder"));
        var member = await ChildEditorAsync(sheet, "Add folder");
        editors = member.Form.GetVisualDescendants().OfType<TextBox>().ToList();
        editors[0].Text = path;
        editors[1].Text = "Forest";
        Click(member.Accept);
        await UntilAsync(() => store.GetProject("botany")?.PrimaryPath == path, "Folder was not saved.");
        Assert.Equal("Forest", Assert.Single(store.GetProject("botany")!.Folders).Label);
        Frame(sheet, "project-folders");
        Click(ButtonNamed(sheet, "Rename"));
        var rename = await ChildEditorAsync(sheet, "Rename project");
        rename.Form.GetVisualDescendants().OfType<TextBox>().First().Text = "Trees";
        Click(rename.Accept);
        await UntilAsync(() => store.GetProject("botany")?.Name == "Trees", "Renaming a project changed its slug.");
        Click(ButtonNamed(sheet, "Archive project"));
        Assert.Empty(store.ListProjects());
        sheet.GetVisualDescendants().OfType<CheckBox>().Single().IsChecked = true;
        Click(ButtonNamed(sheet, "Manage"));
        Click(ButtonNamed(sheet, "Restore project"));
        Assert.Single(store.ListProjects());
        Click(ButtonNamed(sheet, "Manage"));
        Click(ButtonNamed(sheet, "Remove"));
        var confirm = await ChildEditorAsync(sheet, "Remove folder?");
        Click(confirm.Accept);
        await UntilAsync(() => store.GetProject("botany")?.Folders.Count == 0, "Membership was not removed.");
        Click(sheet.Cancel);
        await library;
        Assert.Equal("Acacia", File.ReadAllText(file));
        Assert.Empty(window.CurrentChat.Draft);
        Assert.Empty(store.List());
    });

    [AvaloniaFact]
    public Task ProjectChatNeedsDraftConsentAndDoesNotPersistAOneOffFolder() => WithWindowAsync(async (window, provider) =>
    {
        var path = Directory.CreateDirectory(Path.Combine(window.Host.Profile.Root, "test-workspace")).FullName;
        window.Host.Store.CreateProject("Field guide", [new ProjectFolder(path)]);
        window.CurrentChat.Draft = "Existing fresh draft";
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var library = window.ProjectsAsync();
            var sheet = await ModalAsync(window);
            Click(ButtonNamed(sheet, "Manage"));
            Click(ButtonNamed(sheet, "Chat here"));
            var move = await ModalAsync(window);
            Assert.StartsWith("Move this draft?", move.Title);
            Click(attempt == 0 ? move.Cancel : move.Accept);
            await library;
            Assert.Equal("Existing fresh draft", window.CurrentChat.Draft);
            Assert.Equal(attempt == 0 ? null : path, window.CurrentChat.Workspace);
            Assert.Null(window.Host.Settings.Workspace);
            Assert.Empty(window.Host.Store.List());
        }
        provider.Finish.TrySetResult();
        await window.SendAsync();
        Assert.Equal(path, window.Host.Store.Get(window.CurrentChat.Id!)!.Workspace);
        await window.FreshAsync();
        Assert.Null(window.CurrentChat.Workspace);
    });

    [AvaloniaFact]
    public Task ProjectFolderCanBecomeTheExplicitDefaultForLaterChats() => WithWindowAsync(async (window, provider) =>
    {
        var path = Directory.CreateDirectory(Path.Combine(window.Host.Profile.Root, "one")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(window.Host.Profile.Root, "two")).FullName;
        window.Host.Store.CreateProject("Research", [new(path), new(second)]);
        var library = window.ProjectsAsync();
        var sheet = await ModalAsync(window);
        Click(ButtonNamed(sheet, "Manage"));
        Click(ButtonNamed(sheet, "Use as default", 1));
        Click(ButtonNamed(sheet, "Set primary"));
        Assert.Equal(second, window.Host.Store.GetProject("research")!.PrimaryPath);
        Assert.Equal(second, window.Host.Settings.Workspace);
        Click(sheet.Cancel);
        await library;
        Assert.Null(window.CurrentChat.Workspace);
        window.CurrentChat.Draft = "Other chat";
        provider.Finish.TrySetResult();
        await window.SendAsync();
        Assert.Null(window.Host.Store.Get(window.CurrentChat.Id!)!.Workspace);
        await window.FreshAsync();
        Assert.Equal(second, window.CurrentChat.Workspace);
        var clear = window.ProjectsAsync();
        var again = await ModalAsync(window);
        Click(ButtonNamed(again, "Clear default"));
        Click(again.Cancel);
        await clear;
        Assert.Null(window.Host.Settings.Workspace);
        Assert.Equal(second, window.CurrentChat.Workspace);
    });
}
