using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task FallbackModelsAreReviewedAndApprovedBeforeResending() => WithWindowAsync(async (window, provider) =>
    {
        Assert.Null(window.Host.Settings.Fallbacks);
        var showing = window.SettingsAsync();
        var settings = await ModalAsync(window);
        await ClickApiAsync(settings, "Fallback models");
        var editor = await ChildEditorAsync(settings, "Fallback models");
        await ClickApiAsync(editor, "Add fallback");
        ApiInput(editor, "Fallback base URL").Text = "https://one.example/v1";
        ApiInput(editor, "Fallback key variable").Text = "ORIGINAL_CREDENTIAL";
        ApiInput(editor, "Fallback base URL").Text = "https://backup.example/v1";
        Assert.Empty(ApiInput(editor, "Fallback key variable").Text!);
        ApiInput(editor, "Fallback model ID").Text = "fallback-v2";
        Frame(editor, "fallback-models");
        Click(editor.Accept);
        await UntilAsync(() => !editor.IsVisible, "The route editor did not close.");
        Assert.Null(window.Host.Settings.Fallbacks);
        var tabs = settings.Form.Children.OfType<TabControl>().Single();
        tabs.SelectedIndex = 5;
        settings.UpdateLayout();
        var bridge = settings.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Content is "Offer tools through search");
        bridge.IsChecked = true;
        Click(settings.Accept);
        Assert.True(await showing);
        var disk = window.Host.Profile.Load();
        Assert.True(disk.ToolSearch);
        Assert.Equal("fallback-v2", disk.Fallbacks?.First.Model);
        Assert.Equal("https://backup.example/v1", disk.Fallbacks?.First.BaseUrl);
        Assert.DoesNotContain("ORIGINAL_CREDENTIAL", File.ReadAllText(window.Host.Profile.SettingsPath));

        provider.FailNextRequest = true;
        window.CurrentChat.Draft = "Try another route";
        var sending = window.SendAsync();
        var approval = await ModalAsync(window);
        approval.UpdateLayout();
        var details = approval.Form.Children.OfType<SelectableTextBlock>().Single().Text!;
        Assert.Contains("backup.example", details);
        Assert.Contains("fallback-v2", details);
        Assert.Contains("attachments", details);
        Assert.Empty(window.Host.Store.Usage().Models);
        Frame(approval, "fallback-approval");
        Click(approval.Accept);
        await sending;
        Assert.Equal("fallback-v2", Assert.Single(window.Host.Store.Usage().Models).Model);
        Assert.Equal("local-model", window.CurrentChat.Model);

        showing = window.SettingsAsync();
        settings = await ModalAsync(window);
        await ClickApiAsync(settings, "Fallback models");
        editor = await ChildEditorAsync(settings, "Fallback models");
        await ClickApiAsync(editor, "Remove");
        Click(editor.Accept);
        await UntilAsync(() => !editor.IsVisible, "The editor did not close after removing a route.");
        Click(settings.Cancel);
        Assert.False(await showing);
        Assert.NotNull(window.Host.Profile.Load().Fallbacks);
    });
}
