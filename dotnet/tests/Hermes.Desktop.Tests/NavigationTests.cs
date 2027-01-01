using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hermes.Application;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData("/debug")]
    [InlineData("/v")]
    [InlineData("/VERSION")]
    [InlineData("/palette About Hermes")]
    public Task DesktopNavigationKeepsDraftAndFilesAndDoesNotContactAModel(string command) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var chat = window.CurrentChat;
            chat.SavedText = "Unsent personal message";
            chat.Draft = command;
            chat.Files.Add(DraftImage);
            var sending = window.SendAsync();
            if (command.StartsWith("/palette", StringComparison.Ordinal))
            {
                var menu = await ModalAsync(window);
                Assert.Equal("Command center · Hermes", menu.Title);
                var list = Assert.Single(menu.Form.Children.OfType<ListBox>());
                var filter = Assert.Single(menu.Form.Children.OfType<TextBox>());
                Assert.Equal("About Hermes", filter.Text);
                Assert.Equal("About Hermes", Assert.Single(list.Items));
                Assert.Equal("About Hermes", list.SelectedItem);
                Click(menu.Accept);
            }
            var report = await ModalAsync(window);
            bool debug = command == "/debug";
            Assert.Equal(debug ? "Local diagnostics · Hermes" : "About Hermes · Hermes", report.Title);
            string? contents = Assert.Single(report.Form.Children.OfType<SelectableTextBlock>()).Text;
            Assert.Equal(debug ? HermesDiagnostics.Summary(host.Settings) : HermesDiagnostics.VersionDetails, contents);
            Assert.DoesNotContain(host.Profile.Home, contents);
            Assert.DoesNotContain("Unsent personal message", contents);
            if (debug) Frame(report, "local-diagnostics");
            Click(report.Cancel);
            await sending;
            Assert.Equal("Unsent personal message", chat.Draft);
            Assert.Same(DraftImage, Assert.Single(chat.Files));
            Assert.Empty(host.Store.List());
            chat.Files.Clear();
            chat.SavedText = null;
            chat.Draft = "";
        });

    [AvaloniaTheory]
    [InlineData("/q /debug upload private-key", "idle chat")]
    [InlineData("/queue edit 1 /v", "idle chat")]
    [InlineData("/s /palette accounts", "idle chat")]
    [InlineData("/version private-key", "without arguments")]
    [InlineData("/debug upload private-key", "without arguments")]
    [InlineData("/palette random\nprivate-key", "single search phrase")]
    public Task DesktopNavigationRefusesQueuedAndMalformedCommands(string command, string reason) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = command;
            await window.SendAsync();
            Assert.Contains(reason, chat.Warning);
            Assert.DoesNotContain("private-key", chat.Warning);
            Assert.Equal(command, chat.Draft);
            Assert.Empty(window.Host.Store.List());
            Assert.Empty(chat.LocalQueue);
            chat.Draft = "";
        });
}
