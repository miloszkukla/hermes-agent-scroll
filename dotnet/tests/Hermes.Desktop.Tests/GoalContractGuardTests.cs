using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Desktop.Views;
using Hermes.Storage;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task DesktopGoalContractCannotRunAsASideQuestionBackgroundJobOrSkillArgument() =>
        WithWindowAsync(async (window, provider) =>
        {
            string id = window.Host.CreateInteractiveChat().Id;
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            foreach (var prefix in new[] { "/btw", "/background", "/bg --", "/review", "/example-guide" })
            {
                var line = prefix + " /goal draft Prepare packages";
                Assert.True(MainWindow.IsOperatorCommand(line));
                chat.Draft = line;
                await window.SendAsync();
                Assert.Contains("Type the goal command", chat.Warning);
                Assert.Equal(line, chat.Draft);
                Assert.False(window.Inspector.IsVisible);
            }
            Assert.False(MainWindow.IsOperatorCommand("//example-guide /goal draft Literal"));
            chat.Draft = "/btw";
            await window.SendAsync();
            await UntilAsync(() => InspectorShows(window, "Ask about recent messages"), "Expected the side panel to open.");
            var input = Assert.Single(window.Inspector.GetVisualDescendants().OfType<TextBox>(),
                t => t.PlaceholderText == "Ask about the conversation so far");
            input.Text = "/goal contract outcome Prepare packages";
            Click(Assert.Single(WorkerControls(window, "Ask separately")));
            await UntilAsync(() => InspectorShows(window, "Type the goal command"), "Expected the side panel to refuse a goal.");
            Assert.Equal(0, provider.SideCount);
            Assert.Empty(window.Host.Store.Messages(id));
            Assert.Null(window.Host.Store.GetGoal(id));
            Assert.Equal(0, window.Host.Store.Usage().Requests);
        });

    [AvaloniaFact]
    public Task DesktopGoalContractPreservesSplitPasteAndRejectsNestedOrMalformedCommands() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            var calls = 0;
            provider.ObserveInput = (_, _) => { calls++; return Task.CompletedTask; };
            Assert.True(MainWindow.IsOperatorCommand("/goal draft Objective"));
            Assert.True(MainWindow.IsOperatorCommand("/goal set Check packages\nBoundaries: Core"));
            Assert.False(MainWindow.IsOperatorCommand("//goal draft Literal"));
            chat.Draft = "/goal dr";
            chat.PastedInput = true;
            chat.Draft += "aft List release packages";
            await window.SendAsync();
            Assert.Contains("Type the goal command", chat.Warning);
            Assert.Equal("/goal draft List release packages", chat.Draft);
            chat.Draft = "";
            foreach (var command in new[] { "/goal draft", "/goal contract unknown foo",
                "/goal set Prepare packages\nVerification:", "/queue /goal draft Prepare packages" })
            {
                chat.Draft = command;
                chat.Warning = null;
                await window.SendAsync();
                Assert.NotNull(chat.Warning);
                Assert.Equal(command, chat.Draft);
                Assert.Null(chat.Id);
            }
            chat.Files.Add(DraftImage);
            chat.Draft = "/goal draft Summarize the package";
            await window.SendAsync();
            Assert.Equal(DraftImage, Assert.Single(chat.Files));
            Assert.Null(chat.Id);
            Assert.Empty(chat.LocalQueue);
            Assert.Equal(0, calls);
        });

    [AvaloniaFact]
    public Task DesktopGoalContractInlineAndResumeRequireIndependentReviews() =>
        WithWindowAsync(async (window, provider) =>
        {
            var id = window.Host.CreateInteractiveChat().Id;
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            int calls = 0;
            provider.ObserveInput = (_, _) => { calls++; return Task.CompletedTask; };
            chat.Draft = "/goal --max-turns 2 Review the release\nOutcome: Check the manifest\nBoundaries: Read docs only";
            var pending = window.SendAsync();
            var save = await ContractSheet(window, pending, "Review paused goal");
            Assert.Contains("Check the manifest", ContractReviewText(save));
            Click(save.Accept);
            var run = await ContractSheet(window, pending, "Review goal run");
            Assert.Contains("Read docs only", ContractReviewText(run));
            Click(run.Cancel);
            await pending.WaitAsync(Token);
            Assert.Equal(GoalStatus.Paused, window.Host.CurrentGoal(id)!.Status);
            chat.Draft = "/goal resume";
            pending = window.SendAsync();
            run = await ContractSheet(window, pending, "Review goal run");
            Assert.Contains("Check the manifest", ContractReviewText(run));
            Click(run.Cancel);
            await pending.WaitAsync(Token);
            chat.Draft = "/goal contract clear boundaries";
            pending = window.SendAsync();
            save = await ContractSheet(window, pending, "Review paused goal");
            Click(save.Accept);
            await pending.WaitAsync(Token);
            var current = window.Host.CurrentGoal(id)!;
            Assert.Equal("", current.Contract!.Boundaries);
            Assert.Equal("Check the manifest", current.Contract.Outcome);
            Assert.Equal(2, current.MaxTurns);
            Assert.Equal(0, calls);
            Assert.Empty(window.Host.Store.Messages(id));
        });

    [AvaloniaFact]
    public Task DesktopGoalContractTimeoutClosesProgressAndSuppressesPrivateErrors() =>
        WithWindowAsync(async (window, _) =>
        {
            var id = window.Host.CreateInteractiveChat().Id;
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            window.GoalContractReview = async (_, current, ask, token) =>
            {
                if (!current() || !await ask(new("goal_draft_send", "Review sending one objective",
                    $"Profile   {window.Host.Profile.Name}\nModel   local-model"), token)) return null;
                throw new TimeoutException("private server body");
            };
            chat.Draft = "/goal draft Check installation";
            var pending = window.SendAsync();
            Click((await ContractSheet(window, pending, "Review goal draft")).Accept);
            await pending.WaitAsync(Token);
            Assert.Contains("timed out", chat.Warning);
            Assert.DoesNotContain("private", chat.Warning);
            Assert.Empty(window.OwnedWindows);
            Assert.False(chat.Submitting);
            Assert.Null(window.Host.CurrentGoal(id));
        });
}
