using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task SplitChatsFollowTwoIndependentTurnsAndRestoreBothDrafts() => WithWindowAsync(async (window, provider) =>
    {
        var left = window.CurrentChat;
        left.Draft = "Pause to check the release notes";
        var first = window.SendAsync();
        await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        await UntilAsync(() => left.Items.LastOrDefault()?.Text == "In progress", "The left conversation did not start.");
        left.Draft = "Left draft";
        await window.SplitAsync();
        Assert.True(window.SplitOpen);
        Assert.Same(left, window.OtherPane?.DataContext);
        var right = window.CurrentChat;
        Frame(window, "split-draft");
        Assert.NotSame(left, right);
        Assert.True(window.Chat.Composer.IsFocused);
        window.KeyTextInput("How do I build the app?");
        Assert.Equal("How do I build the app?", right.Draft);
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await UntilAsync(() => right.HasWarning || right.Id != null && !right.Busy, "No response on the right.");
        Assert.Null(right.Warning);
        Assert.Equal("Left draft", left.Draft);
        Assert.NotEqual(left.Id, right.Id);
        right.Draft = "Right draft";
        Frame(window, "split");
        Assert.True(window.OtherPane!.Bounds.Width > 360);
        Assert.True(window.Chat.Bounds.Width > 360);
        window.OtherPane.Composer.Focus();
        Assert.Same(left, window.CurrentChat);
        Assert.Equal("Right draft", window.Host.Store.Get(right.Id!)!.Draft);
        provider.Finish.TrySetResult();
        await first;
        Assert.Equal("Finished", left.Items.Last().Text);
        Assert.Equal(FixtureProvider.Reply, right.Items.Last().Text);
        Assert.Equal("Left draft", window.Chat.Composer.Text);
        await window.OpenAsync(right.Id!);
        Assert.Same(right, window.CurrentChat);
        Assert.Same(left, window.OtherPane?.DataContext);
        await window.CloseCurrentTabAsync();
        Assert.False(window.SplitOpen);
        Assert.Same(left, window.CurrentChat);
        Assert.Equal("Right draft", window.Host.Store.Get(right.Id!)!.Draft);
        Assert.Equal("Left draft", window.Host.Store.Get(left.Id!)!.Draft);
    });

    [AvaloniaFact]
    public Task SplitResizingKeepsTheFocusedChatAndBothOpenTabs() => WithWindowAsync(async (window, _) =>
    {
        var left = window.CurrentChat;
        left.Draft = "Prepare the checklist";
        await window.SendAsync();
        var second = window.Host.CreateChat("Release");
        await window.SplitAsync(second.Id);
        var right = window.CurrentChat;
        right.Draft = "What changed?";
        await window.FreshAsync();
        Assert.Same(left, window.OtherPane?.DataContext);
        await window.OpenAsync(second.Id);
        Assert.Same(left, window.OtherPane?.DataContext);
        Assert.Equal("What changed?", window.CurrentChat.Draft);
        window.Width = 800;
        Frame(window, "split-narrow");
        Assert.False(window.SplitOpen);
        Assert.Equal(second.Id, window.CurrentChat.Id);
        Assert.Equal("What changed?", window.Chat.Composer.Text);
        await window.OpenAsync(left.Id!);
        Assert.Equal(FixtureProvider.Reply, window.CurrentChat.Items.Last().Text);
        Assert.Equal(second.Id, window.Host.Store.Get(second.Id)!.Id);
    });

    [AvaloniaFact]
    public Task PersonalityIsPerChatAndResetsBetweenProfiles() => WithWindowAsync(async (window, _) =>
    {
        var first = window.CurrentChat;
        first.Draft = "/personality teacher";
        await window.SendAsync();
        Assert.Contains("TEACHER", window.Chat.Identity.Text);
        Assert.Empty(window.Host.Store.List());
        first.Draft = "Explain this project";
        await window.SendAsync();
        Assert.Contains("TEACHER", window.Chat.Identity.Text);
        await window.FreshAsync();
        Assert.DoesNotContain("TEACHER", window.Chat.Identity.Text);
        await window.OpenAsync(first.Id!);
        Assert.Contains("TEACHER", window.Chat.Identity.Text);
        await window.SplitAsync();
        var draft = Assert.IsType<ChatViewModel>(window.Chat.DataContext);
        draft.Draft = "/personality technical";
        await window.SendAsync();
        Assert.Contains("TECHNICAL", window.Chat.Identity.Text);
        Assert.Contains("TEACHER", window.OtherPane!.Identity.Text);
        await window.SwitchProfileAsync("test-two");
        Assert.False(window.SplitOpen);
        Assert.DoesNotContain("TECHNICAL", window.Chat.Identity.Text);
        Assert.DoesNotContain("TEACHER", window.Chat.Identity.Text);
    });
}
