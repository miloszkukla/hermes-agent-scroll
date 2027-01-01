using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Storage;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task DesktopRecurringTaskRequiresReviewAndANewBudgetAfterItsLastCheck() =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "/loop 5m Check the release log --times 1";
            var run = window.SendAsync();
            var edit = await ModalAsync(window);
            Assert.Equal("Recurring checks · Hermes", edit.Title);
            Assert.Equal("Check the release log", edit.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "LoopPrompt").Text);
            Frame(edit, "loop-editor");
            Click(ButtonNamed(edit, "Review & run"));
            var review = await ModalAsync(window);
            Assert.Equal("Approval needed · Hermes", review.Title);
            Assert.Equal(0, chat.Loop?.TicksUsed);
            Assert.Empty(window.Host.Store.Messages(chat.Id!));
            Click(review.Accept);
            await run;
            Assert.Null(chat.Warning);
            Assert.True(window.Chat.ReviewLoop.IsEffectivelyVisible);
            Assert.Equal(LoopStatus.Exhausted, chat.Loop!.Status);
            Assert.Equal(1, chat.Loop.TicksUsed);
            Assert.Equal("Recurring check", chat.Items.First().AutomaticPromptLabel);
            Assert.False(chat.Items.First().CanEdit);
            Assert.Equal(FixtureProvider.Reply, chat.Items.Last().Text);
            var manage = window.ManageLoopAsync(chat);
            edit = await ModalAsync(window);
            Click(ButtonNamed(edit, "Review & run"));
            Assert.Contains("fresh budget", edit.Error.Text);
            Click(ButtonNamed(edit, "Remove loop…"));
            var clear = await ChildEditorAsync(edit, "Remove this loop?");
            Click(clear.Accept);
            await manage;
            Assert.Null(chat.Loop);
            Assert.False(window.Chat.ReviewLoop.IsEffectivelyVisible);
            Assert.Equal(2, chat.Items.Count);
        });

    [AvaloniaFact]
    public Task LoopDelayCanBePausedBeforeTheFirstRequestFromItsCard() =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "/loop every 5m Check the build --later --times 2";
            var run = window.SendAsync();
            Click(ButtonNamed(await ModalAsync(window), "Review & run"));
            Click((await ModalAsync(window)).Accept);
            await UntilAsync(() => chat.Loop?.Status == LoopStatus.Running && chat.Activity.StartsWith("Next check"),
                "No next-check time appeared.");
            Assert.False(chat.CanSteer);
            chat.Draft = "Send this after the check";
            chat.Files.Add(DraftImage);
            Click(window.Chat.ReviewLoop);
            var progress = await ModalAsync(window);
            Assert.Equal("Pause loop", progress.Accept.Content);
            Click(progress.Accept);
            await run;
            Assert.False(chat.Busy);
            Assert.Equal(LoopStatus.Paused, chat.Loop!.Status);
            Assert.Equal(0, chat.Loop.TicksUsed);
            Assert.Equal("Send this after the check", chat.Draft);
            Assert.Equal(DraftImage, Assert.Single(chat.Files));
            Assert.Empty(chat.Items);
            Assert.Empty(window.Host.Store.Messages(chat.Id!));
            chat.Files.Clear();
        });

    [AvaloniaFact]
    public Task LoopStopConditionGetsItsOwnModelAssessmentAndPreservesSavedGoal() =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "/goal set Prepare slides";
            await window.SendAsync();
            var saved = chat.Goal!;
            chat.Draft = "/loop Find the installed SDK --until the runtime is identified";
            var run = window.SendAsync();
            Click(ButtonNamed(await ModalAsync(window), "Review & run"));
            Click((await ModalAsync(window)).Accept);
            await run;
            Assert.Null(chat.Warning);
            Assert.Equal(LoopStatus.Done, chat.Loop!.Status);
            Assert.Contains("Model assessed", chat.Loop.Reason);
            Assert.Equal(34, chat.InputTokens);
            Assert.Equal(saved.Revision, window.Host.CurrentGoal(chat.Id!)!.Revision);
            Assert.Equal(GoalStatus.Paused, chat.Goal!.Status);
            Assert.True(window.Chat.ReviewLoop.IsEffectivelyVisible);
            Assert.True(window.Chat.ReviewGoal.IsEffectivelyVisible);
            Frame(window, "chat-automation");
        });
}
