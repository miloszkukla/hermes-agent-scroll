using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.Gateway;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task GatewayAddressesSaveOnlyDestinationsAndNeedSeparateStartConsent() =>
        WithWindowAsync(async (window, _) =>
        {
            var connecting = window.GatewayAsync();
            var dialog = await ModalAsync(window);
            var mode = dialog.GetVisualDescendants().OfType<ComboBox>().Single(b => b.SelectedItem is "Installed Hermes CLI");
            mode.SelectedIndex = 3;
            ApiInput(dialog, "https://gateway.example.com").Text = "https://example.test/team";
            var token = ApiInput(dialog, "Remote gateway credential");
            token.Text = "private-session-value";
            await ClickApiAsync(dialog, "Save address");
            var editor = await ChildEditorAsync(dialog, "Save address");
            ApiInput(editor, "Connection name").Text = "Team";
            Click(editor.Accept);
            var book = new GatewayBookmarks(window.Host.Profile);
            await UntilAsync(() => book.List().Count == 1, "The server address was not saved.");
            Assert.DoesNotContain("private-session-value", File.ReadAllText(book.FilePath));
            mode.SelectedIndex = 4;
            dialog.UpdateLayout();
            Assert.Empty(token.Text!);
            ApiInput(dialog, "user@host or SSH alias").Text = "developer@lab";
            ApiInput(dialog, "Remote profile").Text = "research";
            ApiInput(dialog, "From SSH config").Text = "2222";
            var start = dialog.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Content is "Start the remote gateway if needed");
            start.IsChecked = true;
            ApiInput(dialog, "Hermes on remote host").Text = "/opt/hermes/bin/hermes";
            Assert.False(start.IsChecked);
            start.IsChecked = true;
            Frame(dialog, "ssh-connection");
            await ClickApiAsync(dialog, "Save address");
            editor = await ChildEditorAsync(dialog, "Save address");
            ApiInput(editor, "Connection name").Text = "Lab";
            Click(editor.Accept);
            await UntilAsync(() => book.List().Count == 2, "The SSH destination was not saved.");
            var rows = book.List();
            Assert.True(rows[0].IsSsh);
            Assert.Equal(2222, rows[0].Port);
            Assert.Equal("research", rows[0].GatewayProfile);
            Assert.Equal(RemoteGatewayAuthentication.SessionToken, rows[1].Authentication);
            Assert.DoesNotContain("start", File.ReadAllText(book.FilePath));
            var saved = dialog.GetVisualDescendants().OfType<ComboBox>().Single(b => b.PlaceholderText == "Choose a saved address");
            await UntilAsync(() => saved.ItemCount == 2, "The address picker was not refreshed.");
            saved.SelectedIndex = 1;
            dialog.UpdateLayout();
            Assert.Equal("Remote Hermes server", mode.SelectedItem);
            token.Text = "second-private-value";
            saved.SelectedIndex = 0;
            dialog.UpdateLayout();
            Assert.Equal("SSH gateway", mode.SelectedItem);
            Assert.False(start.IsChecked);
            Assert.Empty(token.Text!);
            ApiInput(dialog, "Remote profile").Text = "backup";
            Assert.Equal(-1, saved.SelectedIndex);
            saved.SelectedIndex = 0;
            Assert.Equal("research", ApiInput(dialog, "Remote profile").Text);
            await ClickApiAsync(dialog, "Forget");
            editor = await ChildEditorAsync(dialog, "Forget address?");
            Click(editor.Accept);
            await UntilAsync(() => book.List().Count == 1, "The bookmark was not removed.");
            Assert.Equal("Team", Assert.Single(book.List()).Name);
            Click(dialog.Cancel);
            await connecting;
            Assert.False(window.CurrentChat.Remote);
            Assert.Empty(window.Host.Store.List());
        });

    [AvaloniaFact]
    public Task TokenPriceEditorRejectsInvalidRatesAndShowsPartialCosts() => WithWindowAsync(async (window, _) =>
    {
        var id = window.Host.CreateChat("Local price test").Id;
        window.Host.Store.AddUsage(id, 1_000_000, 50, "local-model");
        var showing = window.SettingsAsync();
        var settings = await ModalAsync(window);
        await ClickApiAsync(settings, "Token prices");
        var editor = await ChildEditorAsync(settings, "Token prices");
        var json = ApiInput(editor, "JSON configuration");
        json.Text = """{"models":{"local-model":{"input":-1}}}""";
        Click(editor.Accept);
        await UntilAsync(() => editor.Error.IsVisible, "A negative price was not rejected.");
        Assert.False(File.Exists(UsagePricing.FilePath(window.Host.Profile)));
        json.Text = """{"models":{"local-model":{"input":2}}}""";
        Click(editor.Accept);
        await UntilAsync(() => !editor.IsVisible, "The rate card was not saved.");
        Click(settings.Cancel);
        Assert.False(await showing);
        var viewing = window.UsageAsync();
        var report = await ModalAsync(window);
        Frame(report, "estimated-cost");
        Assert.Contains(report.GetVisualDescendants().OfType<TextBlock>(), label =>
            label.Text?.Contains("~$2.00") == true && label.Text.Contains("partial"));
        Click(report.Cancel);
        await viewing;
    });
}
