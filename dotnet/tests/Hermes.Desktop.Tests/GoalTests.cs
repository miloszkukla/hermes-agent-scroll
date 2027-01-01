using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Storage;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task DesktopGoalKeepsUnsentInputAndShowsEvidenceWithoutAddingPrivateChecks() =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "For another turn";
            chat.Files.Add(DraftImage);
            var pending = window.ManageGoalAsync(chat);
            var editor = await ModalAsync(window);
            var objective = editor.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "GoalObjective");
            objective.Text = "Identify the tools needed to build this project";
            Click(ButtonNamed(editor, "Add criterion"));
            editor.UpdateLayout();
            editor.GetVisualDescendants().OfType<TextBox>().Single(b => b.PlaceholderText == "One observable result")
                .Text = "Name the runtime and desktop framework";
            editor.GetVisualDescendants().OfType<NumericUpDown>().Single().Value = 2;
            Frame(editor, "goal-editor");
            Click(ButtonNamed(editor, "Review & run"));
            var review = await ModalAsync(window);
            Assert.Equal("Approval needed · Hermes", review.Title);
            Assert.Empty(window.Host.Store.Messages(chat.Id!));
            Frame(review, "goal-approval");
            Click(review.Accept);
            await pending;
            Assert.Null(chat.Warning);
            Assert.Equal(GoalStatus.Done, chat.Goal!.Status);
            Assert.Equal(1, chat.Goal.TotalTurns);
            Assert.Equal(2, chat.Goal.MaxTurns);
            Assert.Equal("Name the runtime and desktop framework", Assert.Single(chat.Goal.Criteria));
            Assert.Equal("For another turn", chat.Draft);
            Assert.Equal(DraftImage, Assert.Single(chat.Files));
            Assert.Equal("For another turn", window.Host.Store.Get(chat.Id!)!.Draft);
            Assert.Equal(34, chat.InputTokens);
            Assert.Equal(20, chat.OutputTokens);
            Assert.Collection(chat.Items, prompt =>
            {
                Assert.True(prompt.IsAutomaticPrompt);
                Assert.False(prompt.CanEdit);
                Assert.False(prompt.ShowUserContent);
                Assert.False(prompt.HasAttachments);
                Assert.DoesNotContain("For another turn", prompt.Text);
                prompt.Expanded = true;
                Assert.True(prompt.ShowUserContent);
                prompt.Expanded = false;
            }, reply => Assert.Equal(FixtureProvider.Reply, reply.Text));
            Assert.True(window.Chat.ReviewGoal.IsEffectivelyVisible);
            chat.Files.Clear();
            Frame(window, "goal-complete");
            await window.FreshAsync();
            await window.OpenAsync(chat.Id!);
            Assert.Equal(GoalStatus.Done, window.CurrentChat.Goal!.Status);
            Assert.Equal(chat.Draft, window.CurrentChat.Draft);
        });

    [AvaloniaFact]
    public Task GoalSlashCommandsOnlyRunAfterApprovalAndPreserveEditsAcrossWindows() =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "/goal set Prepare release notes";
            await window.SendAsync();
            chat.Draft = "/subgoal add List packages";
            await window.SendAsync();
            Assert.Equal("List packages", Assert.Single(chat.Goal!.Criteria));
            chat.Draft = "/goal resume 8";
            var run = window.SendAsync();
            Click((await ModalAsync(window)).Cancel);
            await run;
            Assert.Equal(0, chat.Goal.TotalTurns);
            Assert.Equal(AgentHost.DefaultGoalTurns, chat.Goal.MaxTurns);
            Assert.Empty(window.Host.Store.Messages(chat.Id!));
            var edit = window.ManageGoalAsync(chat);
            var editor = await ModalAsync(window);
            editor.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "GoalObjective").Text = "Stale";
            using var peer = new AgentHost(window.Host.Profile);
            peer.SaveGoal(chat.Id!, chat.Goal.Revision, "Online help", []);
            Click(editor.Accept);
            await UntilAsync(() => editor.Error.IsVisible, "A stale editor overwrote another client.");
            Assert.Contains("changed", editor.Error.Text);
            Click(editor.Cancel);
            await edit;
            await UntilAsync(() => chat.Goal?.Objective == "Online help", "New goal did not arrive.");
            var clear = window.ManageGoalAsync(chat);
            editor = await ModalAsync(window);
            Click(ButtonNamed(editor, "Clear goal…"));
            var confirm = await ChildEditorAsync(editor, "Clear goal?");
            Click(confirm.Accept);
            await clear;
            Assert.Null(chat.Goal);
            Assert.Null(peer.CurrentGoal(chat.Id!));
        });

    [AvaloniaFact]
    public Task DesktopCanPauseAnotherClientsGoalWithoutStealingExistingInputOrOwnership() =>
        WithWindowAsync(async (window, _) =>
        {
            var provider = new FixtureProvider { WaitForGoalCheck = true };
            using var peer = new AgentHost(window.Host.Profile, _ => provider);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var id = peer.CreateChat().Id;
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            chat.Draft = "Review the manual changes later";
            var goal = peer.SaveGoal(id, 0, "Review installation instructions", []);
            var running = peer.RunGoalAsync(id, goal.Revision, new(Approve: (_, _) => Task.FromResult(true)), cancel.Token);
            try
            {
                await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
                await UntilAsync(() => chat.WorkingElsewhere && chat.Goal?.Status == GoalStatus.Running &&
                    chat.Items.Count == 2, "The other client's running goal is missing.");
                Assert.False(chat.CanSteer);
                Assert.False(chat.CanPost);
                Click(window.Chat.ReviewGoal);
                var progress = await ModalAsync(window);
                Assert.Equal("Pause goal", progress.Accept.Content);
                Click(progress.Accept);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10), Token));
                await UntilAsync(() => !chat.WorkingElsewhere && chat.Goal?.Status == GoalStatus.Paused,
                    "The paused goal stayed busy.");
                Assert.Equal(1, chat.Goal!.TotalTurns);
                Assert.True(chat.CanPost);
                Assert.Equal("Review the manual changes later", chat.Draft);
            }
            finally
            {
                await cancel.CancelAsync();
                provider.Finish.TrySetResult();
            }
        });

    [AvaloniaFact]
    public Task DesktopStopCancelsGoalCheckAndHeldQueueRemainsUnsent() =>
        WithWindowAsync(async (window, provider) =>
        {
            provider.WaitForGoalCheck = true;
            var chat = window.CurrentChat;
            chat.Draft = "/goal Document the release";
            var run = window.SendAsync();
            var editor = await ModalAsync(window);
            Click(ButtonNamed(editor, "Review & run"));
            Click((await ModalAsync(window)).Accept);
            await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await UntilAsync(() => chat.Activity == "Checking goal…", "The goal check is not visible.");
            Assert.True(chat.Busy);
            Assert.False(chat.CanSteer);
            window.Host.Store.EnqueueInput(chat.Id!, "saved for later", []);
            await window.StopAsync();
            await run;
            Assert.False(chat.Busy);
            Assert.Equal(GoalStatus.Paused, chat.Goal!.Status);
            Assert.Equal("saved for later", Assert.Single(chat.LocalQueue).Text);
            Assert.Equal("Held · 1", chat.QueueLabel);
            Assert.Equal(2, chat.Items.Count);
        });
}
