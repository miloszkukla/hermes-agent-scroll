using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hermes.Desktop.ViewModels;
using Hermes.Desktop.Views;
using Hermes.Storage;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static Button ReactionButton(ChatView pane, ChatItem item)
    {
        pane.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return Assert.Single(pane.Transcript.GetVisualDescendants().OfType<Button>(), b =>
            b.IsEffectivelyVisible && b.DataContext == item && AutomationProperties.GetName(b) == item.ReactionLabel);
    }

    private static async Task<Button[]> OpenReactionPickerAsync(ChatView pane, ChatItem item)
    {
        var trigger = ReactionButton(pane, item);
        Assert.True(trigger.IsEffectivelyEnabled);
        Click(trigger);
        await UntilAsync(() => pane.ReactionPicker is { IsOpen: true }, "No quick reactions picker appeared.");
        var grid = Assert.IsType<Grid>(pane.ReactionPicker!.Content);
        grid.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var choices = grid.Children.OfType<Button>().ToArray();
        Assert.Equal(6, choices.Length);
        Assert.All(choices, choice =>
        {
            Assert.True(choice.IsEffectivelyVisible);
            Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(choice)));
            Assert.NotNull(ToolTip.GetTip(choice));
        });
        return choices;
    }

    [AvaloniaFact]
    public Task QuickReactionsRequireAnExplicitPrivateSettingAndOffPreservesSavedChoices() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            string id = host.CreateChat("Private note").Id;
            host.Store.Append(id, new("user", "A note"));
            await window.OpenAsync(id);
            var item = Assert.Single(window.CurrentChat.Items);
            await UntilAsync(() => item.Reaction != null, "No private row was observed.");
            Assert.False(item.ShowReaction);
            var editing = window.SettingsAsync();
            var parent = await ModalAsync(window);
            var tabs = parent.GetVisualDescendants().OfType<TabControl>().First();
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => t.Header is "Behavior");
            Click(ButtonNamed(parent, "Quick reactions"));
            var sheet = await ChildEditorAsync(parent, "Quick reactions");
            var toggle = Assert.Single(sheet.Form.Children.OfType<CheckBox>());
            Assert.False(toggle.IsChecked);
            toggle.IsChecked = true;
            Click(sheet.Cancel);
            Assert.False(host.Store.ReadReactionMode().Enabled);
            Click(ButtonNamed(parent, "Quick reactions"));
            sheet = await ChildEditorAsync(parent, "Quick reactions");
            Assert.Single(sheet.Form.Children.OfType<CheckBox>()).IsChecked = true;
            Frame(sheet, "quick-reactions-setting");
            Click(sheet.Accept);
            await UntilAsync(() => !sheet.IsVisible, "The reaction setting was not saved.");
            Click(parent.Cancel);
            await editing;
            await UntilAsync(() => item.CanReact, "The private chat did not acquire reaction controls.");
            Assert.True(host.Store.ReadReactionMode().Enabled);
            Click((await OpenReactionPickerAsync(window.Chat, item))[0]);
            await UntilAsync(() => item.ReactionIcon == "❤️", "Love was not applied.");
            using var peer = new SessionStore(host.Profile.SessionsPath);
            peer.SetReactionMode(peer.ReadReactionMode(), false);
            await UntilAsync(() => !item.CanReact, "Another client's preference was missed.");
            Assert.True(item.ShowReaction);
            Assert.Equal("❤️", item.ReactionIcon);
            Assert.False(ReactionButton(window.Chat, item).IsEffectivelyEnabled);
            Assert.Equal("Reaction · Love", item.ReactionLabel);
        });

    [AvaloniaFact]
    public Task QuickReactionPickerSupportsCommittedRepliesKeyboardSelectionAndRemoval() =>
        WithWindowAsync(async (window, _) =>
        {
            var store = window.Host.Store;
            store.SetReactionMode(store.ReadReactionMode(), true);
            var chat = window.CurrentChat;
            chat.Draft = "A quick check";
            await window.SendAsync();
            var user = Assert.Single(chat.Items, row => row.IsUser);
            var answer = Assert.Single(chat.Items, row => row.IsAssistant);
            await UntilAsync(() => user.CanReact && answer.CanReact, "A new local turn had no picker.");
            chat.Draft = "Unsent draft";
            var choices = await OpenReactionPickerAsync(window.Chat, answer);
            Assert.Equal(["React with Love", "React with Like", "React with Dislike", "React with Laugh",
                "React with Emphasis", "React with Question"], choices.Select(AutomationProperties.GetName));
            Assert.True(choices[0].IsFocused);
            choices[0].RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
            Assert.True(choices[1].IsFocused);
            Click(choices[1]);
            await UntilAsync(() => answer.ReactionIcon == "👍", "Like did not commit.");
            Assert.Null(user.Reaction?.Emoji);
            Click((await OpenReactionPickerAsync(window.Chat, answer))[3]);
            await UntilAsync(() => answer.ReactionIcon == "😂", "Laugh did not replace Like.");
            choices = await OpenReactionPickerAsync(window.Chat, answer);
            Assert.Equal("Remove Laugh reaction", AutomationProperties.GetName(choices[3]));
            Assert.True(choices[3].IsFocused);
            Assert.Contains("selected", ReactionButton(window.Chat, answer).Classes);
            Click(choices[3]);
            await UntilAsync(() => answer.Reaction?.Emoji == null, "Retapping did not clear the reaction.");
            Assert.Equal("Unsent draft", chat.Draft);
            Assert.Equal(["user", "assistant"], store.Messages(chat.Id!).Where(row => row.Role != "system").Select(row => row.Role));
        });

    [AvaloniaFact]
    public Task QuickReactionsFollowTheOlderPageAndStalePickersCannotReplaceAnotherWindowsChoice() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            string id = host.CreateChat("History").Id;
            host.Store.SetReactionMode(host.Store.ReadReactionMode(), true);
            var previous = host.Store.AppendBatch(id, SavedConversation(180));
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            await window.LocateMessageAsync(chat, previous[2].Sequence);
            Assert.True(chat.ReadingHistory);
            var old = chat.DisplayedItems[0];
            await UntilAsync(() => old.CanReact, "The selected history page was skipped.");
            var choices = await OpenReactionPickerAsync(window.Chat, old);
            using var peer = new SessionStore(host.Profile.SessionsPath);
            var exact = peer.Message(id, old.Source.Sequence)!;
            var state = Assert.Single(peer.ReadReactions(id, [exact])).Value;
            peer.SetReaction(state, "❓");
            await UntilAsync(() => old.ReactionIcon == "❓", "The page did not reflect the other client's choice.");
            Click(choices[4]);
            await UntilAsync(() => chat.Warning?.Contains("reaction changed") == true, "The stale picker was accepted.");
            Assert.Equal("❓", Assert.Single(peer.ReadReactions(id, [exact])).Value.Emoji);
            Click(window.Chat.ReturnToLive);
            var tail = chat.Items[^1];
            await UntilAsync(() => tail.CanReact, "The live page did not regain its picker.");
            Assert.Null(tail.Reaction?.Emoji);
            await window.LocateMessageAsync(chat, previous[2].Sequence);
            await UntilAsync(() => chat.DisplayedItems[0].ReactionIcon == "❓", "A page change lost the badge.");
        });

    [AvaloniaFact]
    public Task QuickReactionButtonsFitBothNarrowPanesAndAPickerDoesNotFollowATabSwitch() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            window.Width = 905;
            window.Height = 650;
            host.Store.SetReactionMode(host.Store.ReadReactionMode(), true);
            string left = host.CreateChat("First").Id, right = host.CreateChat("Second").Id;
            foreach (var id in new[] { left, right })
                host.Store.AppendBatch(id, [new("user", "Question"), new("assistant", "Answer")]);
            Frame(window, "quick-reactions-before");
            await window.OpenAsync(left);
            await window.SplitAsync(right);
            var selected = window.CurrentChat;
            var other = Assert.IsType<ChatViewModel>(window.OtherPane!.DataContext);
            await UntilAsync(() => other.Items.Concat(selected.Items).All(row => row.CanReact), "A pane lost its controls.");
            Click((await OpenReactionPickerAsync(window.Chat, selected.Items[0]))[4]);
            await UntilAsync(() => selected.Items[0].ReactionIcon == "‼️", "No badge was visible.");
            Frame(window, "quick-reactions-split");
            foreach (var pane in new[] { window.Chat, window.OtherPane! })
            foreach (var item in ((ChatViewModel)pane.DataContext!).Items)
            {
                var button = ReactionButton(pane, item);
                var point = button.TranslatePoint(default, pane.Transcript)!.Value;
                Assert.InRange(point.X, 0, pane.Transcript.Bounds.Width - button.Bounds.Width + 1);
                Assert.InRange(point.Y, 0, pane.Transcript.Bounds.Height - button.Bounds.Height + 1);
            }
            var stale = await OpenReactionPickerAsync(window.Chat, selected.Items[1]);
            var id3 = host.CreateChat("Third").Id;
            await window.OpenAsync(id3);
            Click(stale[1]);
            Assert.Equal(id3, window.CurrentChat.Id);
            var answer = selected.Items[1].Source;
            Assert.Null(Assert.Single(host.Store.ReadReactions(right, [answer])).Value.Emoji);
        });
}
