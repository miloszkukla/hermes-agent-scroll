using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task DesktopDisplayRedrawsBothPanesAndKeepsTheTimeOutOfPrompts() => WithWindowAsync(async (window, _) =>
    {
        var chat = window.CurrentChat;
        Assert.True(window.Chat.ShowTimestamps);
        chat.Draft = "A prompt without a time";
        await window.SendAsync();
        var left = window.Chat;
        await UntilAsync(() => chat.Items.LastOrDefault()?.Time.Length == 5, "No assistant time.");
        var label = chat.Items.Last().Time;
        TextBlock[] Labels() => left.GetVisualDescendants().OfType<TextBlock>().Where(b => b.Text == label).ToArray();
        await UntilAsync(() => Labels().Any(b => b.IsVisible), "No transcript labels.");
        Assert.Equal("A prompt without a time", chat.Items.First().Text);
        var lines = chat.Items.Select(m => m.Text).ToArray();
        chat.Draft = "/timestamps off";
        await window.SendAsync();
        Assert.False(DisplayPreferences.Read(window.Host.Profile).Timestamps);
        Assert.True(chat.IsNotice);
        Assert.False(left.ShowTimestamps);
        Assert.NotEmpty(Labels());
        Assert.All(Labels(), b => Assert.False(b.IsVisible));
        await window.SplitAsync();
        Assert.False(window.Chat.ShowTimestamps);
        Assert.False(window.OtherPane!.ShowTimestamps);
        var right = window.CurrentChat;
        right.SavedText = "Local draft";
        right.Draft = "/TS";
        await window.SendAsync();
        Assert.Equal("Local draft", right.Draft);
        Assert.True(window.Chat.ShowTimestamps);
        Assert.True(window.OtherPane.ShowTimestamps);
        Assert.True(DisplayPreferences.Read(window.Host.Profile).Timestamps);
        Assert.Contains(Labels(), b => b.IsVisible);
        Assert.Equal(lines, chat.Items.Select(m => m.Text));
        right.SavedText = null;
        right.Draft = "";
    });

    [AvaloniaFact]
    public Task DesktopDisplayStartsFromPrivateChoiceAndIsolatesChangesByProfile() => WithWindowAsync(async (window, _) =>
    {
        Assert.False(window.Chat.ShowTimestamps);
        window.CurrentChat.Draft = "/ts status";
        await window.SendAsync();
        Assert.Contains("off", window.CurrentChat.Warning);
        await window.SwitchProfileAsync("reviewer");
        Assert.True(window.Chat.ShowTimestamps);
        Assert.Null(DisplayPreferences.Read(window.Host.Profile).Timestamps);
        await window.SwitchProfileAsync("default");
        Assert.False(window.Chat.ShowTimestamps);
        Assert.Equal(BusyIndicator.Emoji, DisplayPreferences.Read(window.Host.Profile).Indicator);
    }, host =>
    {
        DisplayPreferences.SetTimestamps(host.Profile, false);
        DisplayPreferences.SetIndicator(host.Profile, BusyIndicator.Emoji);
    });

    [AvaloniaFact]
    public Task DesktopDisplayKeepsWarningsAndServiceControlsWhenStatsAreHidden() => WithWindowAsync(async (window, _) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "/sb off";
        await window.SendAsync();
        Assert.False(window.UsageButton.IsVisible);
        Assert.False(window.ContextButton.IsVisible);
        Assert.True(window.PauseIndicator.IsVisible);
        Assert.True(window.Status.IsVisible);
        chat.Draft = "/statusbar status";
        await window.SendAsync();
        Assert.Contains("off", chat.Warning);
        chat.Draft = "/statusbar";
        await window.SendAsync();
        Assert.True(window.UsageButton.IsVisible);
        Assert.True(window.ContextButton.IsVisible);
        Assert.False(File.Exists(Path.Combine(window.Host.Profile.Home, "display.json")));
        Assert.Empty(window.Host.Store.List());
    });

    [AvaloniaFact]
    public Task DesktopDisplayConnectedChoicesNeverWriteThePrivateProfile() =>
        WithGatewayWindowAsync(false, async (window, _, _, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "/ts off";
            await window.SendAsync();
            Assert.Contains("connection only", chat.Warning);
            Assert.False(window.Chat.ShowTimestamps);
            Assert.Null(DisplayPreferences.Read(window.Host.Profile).Timestamps);
            Assert.Null(chat.Id);
            Assert.Empty(window.Host.Store.List());
        });

    [AvaloniaTheory]
    [InlineData("/timestamps later", "/ts on")]
    [InlineData("/ts off\non", "/ts on")]
    [InlineData("/sb indicator ascii", "terminal options")]
    [InlineData("/statusbar battery on", "terminal options")]
    [InlineData("/q /ts off", "idle chat")]
    [InlineData("/queue edit 1 /sb off", "idle chat")]
    [InlineData("/s /statusbar", "idle chat")]
    public Task DesktopDisplayRejectsQueueAndInvalidActions(string command, string reason) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = command;
            await window.SendAsync();
            Assert.Contains(reason, chat.Warning);
            Assert.Equal(command, chat.Draft);
            Assert.True(window.Chat.ShowTimestamps);
            Assert.True(window.UsageButton.IsVisible);
            Assert.Empty(chat.LocalQueue);
            Assert.Empty(window.Host.Store.List());
            Assert.Null(DisplayPreferences.Read(window.Host.Profile).Timestamps);
            chat.Draft = "";
        });

    [AvaloniaFact]
    public Task DesktopDisplayLeavesDamagedPreferencesAlone() => WithWindowAsync(async (window, _) =>
    {
        string path = Path.Combine(window.Host.Profile.Home, "display.json");
        await File.WriteAllTextAsync(path, "invalid", Token);
        window.CurrentChat.Draft = "/ts off";
        await window.SendAsync();
        Assert.True(window.Chat.ShowTimestamps);
        Assert.Contains("Could not save", window.CurrentChat.Warning);
        Assert.Equal("invalid", await File.ReadAllTextAsync(path, Token));
        Assert.Empty(window.Host.Store.List());
    });
}
