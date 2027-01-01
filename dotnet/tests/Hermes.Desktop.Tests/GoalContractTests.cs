using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.Storage;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private const string ContractJson = """
        {"outcome":"Both files listed","verification":"Compare sizes","constraints":"Keep file names","boundaries":"Only docs","stop_when":"Ask if a file is missing"}
        """;

    private static string ContractReviewText(Sheet sheet)
    {
        sheet.UpdateLayout();
        var body = sheet.GetVisualDescendants().OfType<SelectableTextBlock>().Single(c => c.Name == "GoalReviewText");
        return body.Text ?? "";
    }

    private static async Task<Sheet> ContractSheet(MainWindow window, Task pending, string title)
    {
        await UntilAsync(() => pending.IsCompleted || window.OwnedWindows.OfType<Sheet>().Any(w =>
            w.IsVisible && w.Title == title + " · Hermes"), "No dialog for " + title);
        Assert.False(pending.IsCompleted, window.CurrentChat.Warning ?? "Unexpected end before " + title);
        return await ModalAsync(window);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DesktopGoalContractDraftReviewsSendAndSaveSeparately(bool compact) =>
        WithWindowAsync(async (window, provider) =>
        {
            if (compact)
            {
                window.Width = window.MinWidth;
                window.Height = window.MinHeight;
                Frame(window, "goal-contract-window");
            }
            var chat = window.CurrentChat;
            var calls = 0;
            provider.RepeatProposal = ContractJson;
            provider.ObserveInput = (messages, _) =>
            {
                calls++;
                Assert.Equal(["system", "user"], messages.Select(m => m.Role));
                Assert.Contains("Check the release manifest", messages[1].Content);
                return Task.CompletedTask;
            };
            chat.Draft = "/goal draft Check the release manifest";
            var pending = window.SendAsync();
            var blank = await ContractSheet(window, pending, "Create a chat for this goal?");
            Assert.Null(chat.Id);
            Click(blank.Accept);
            var send = await ContractSheet(window, pending, "Review goal draft");
            Assert.Equal("New chat", chat.Title);
            Assert.Equal(0, calls);
            Assert.Contains("local-model", ContractReviewText(send));
            Assert.Contains("Check the release manifest", ContractReviewText(send));
            InWindow(send, send.Accept);
            InWindow(send, send.Cancel);
            Click(send.Accept);
            var progress = await ContractSheet(window, pending, "Drafting goal contract");
            var save = await ChildEditorAsync(progress, "Review paused goal");
            var body = ContractReviewText(save);
            Assert.Contains("Both files listed", body);
            Assert.Contains("Compare sizes", body);
            Assert.Contains("Keep file names", body);
            Assert.Contains("Only docs", body);
            Assert.Contains("Ask if a file is missing", body);
            Assert.Null(window.Host.CurrentGoal(chat.Id!));
            Frame(save, compact ? "goal-contract-compact" : "goal-contract-wide");
            InWindow(save, save.Accept);
            InWindow(save, save.Cancel);
            Click(compact ? save.Cancel : save.Accept);
            await pending.WaitAsync(Token);
            Assert.Equal(1, calls);
            Assert.Empty(window.Host.Store.Messages(chat.Id!));
            Assert.Empty(window.Host.Store.Get(chat.Id!)!.Draft);
            Assert.Empty(chat.Draft);
            Assert.False(chat.Submitting);
            if (compact) Assert.Null(window.Host.CurrentGoal(chat.Id!));
            else
            {
                Assert.Equal("Both files listed", window.Host.CurrentGoal(chat.Id!)!.Contract?.Outcome);
                Assert.Equal(GoalStatus.Paused, chat.Goal!.Status);
            }
        });

    [AvaloniaFact]
    public Task DesktopGoalContractEditAndClearPreservePendingInputAndReviewEveryRun() =>
        WithWindowAsync(async (window, provider) =>
        {
            var id = window.Host.CreateInteractiveChat().Id;
            var original = window.Host.SaveGoal(id, 0, "Review installation instructions", ["Check the commands"]);
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            var calls = 0;
            provider.ObserveInput = (_, _) => { calls++; return Task.CompletedTask; };
            chat.Draft = "For another turn";
            chat.Files.Add(DraftImage);
            var pending = window.ManageGoalAsync(chat);
            var editor = await ModalAsync(window);
            var fields = editor.GetVisualDescendants().OfType<TextBox>().Where(f => f.Name?.StartsWith("Goal") == true)
                .ToDictionary(f => f.Name!);
            fields["GoalOutcome"].Text = "List supported systems";
            fields["GoalVerification"].Text = "Quote the installation section";
            fields["GoalConstraints"].Text = "Keep the old wording";
            fields["GoalBoundaries"].Text = "Read the manual";
            fields["GoalStopWhen"].Text = "Stop on missing instructions";
            fields["GoalStopWhen"].BringIntoView();
            Frame(editor, "goal-contract-editor");
            Click(ButtonNamed(editor, "Review & run"));
            var save = await ChildEditorAsync(editor, "Review paused goal");
            Assert.Equal(original.Revision, window.Host.CurrentGoal(id)!.Revision);
            Assert.Contains("Stop on missing instructions", ContractReviewText(save));
            Click(save.Accept);
            var run = await ContractSheet(window, pending, "Review goal run");
            Assert.Contains("Quote the installation section", ContractReviewText(run));
            Click(run.Cancel);
            await pending.WaitAsync(Token);
            var saved = window.Host.CurrentGoal(id)!;
            Assert.NotNull(saved.Contract);
            Assert.Equal(original.Criteria, saved.Criteria);
            Assert.Equal("For another turn", chat.Draft);
            Assert.Equal(DraftImage, Assert.Single(chat.Files));
            Assert.Equal(0, calls);
            pending = window.ManageGoalAsync(chat);
            editor = await ModalAsync(window);
            Assert.Equal("List supported systems", editor.GetVisualDescendants()
                .OfType<TextBox>().Single(f => f.Name == "GoalOutcome").Text);
            Click(ButtonNamed(editor, "Clear fields"));
            Click(editor.Accept);
            save = await ChildEditorAsync(editor, "Review paused goal");
            Assert.Contains("No completion contract", ContractReviewText(save));
            Click(save.Accept);
            await pending.WaitAsync(Token);
            Assert.Null(window.Host.CurrentGoal(id)!.Contract);
            Assert.Equal("For another turn", chat.Draft);
            Assert.Equal(DraftImage, Assert.Single(chat.Files));
            Assert.Empty(window.Host.Store.Messages(id));
            Assert.Equal(0, calls);
        });

    [AvaloniaFact]
    public Task DesktopGoalContractCancelDuringDispatchStopsAndRetainsPriorGoal() =>
        WithWindowAsync(async (window, provider) =>
        {
            var id = window.Host.CreateInteractiveChat().Id;
            var previous = window.Host.SaveGoal(id, 0, "Review the package", []);
            await window.OpenAsync(id);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.ObserveInput = async (_, token) =>
            {
                provider.Streaming.TrySetResult();
                try { await provider.Finish.Task.WaitAsync(token); }
                finally { stopped.TrySetResult(); }
            };
            var chat = window.CurrentChat;
            chat.Draft = "/goal draft Review the package manifest";
            var pending = window.SendAsync();
            Click((await ContractSheet(window, pending, "Review goal draft")).Accept);
            await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(8), Token);
            var progress = await ContractSheet(window, pending, "Drafting goal contract");
            Click(progress.Cancel);
            await pending.WaitAsync(Token);
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(8), Token);
            Assert.False(chat.Submitting);
            Assert.Equal(previous.Revision, window.Host.CurrentGoal(id)!.Revision);
            Assert.Empty(window.Host.Store.Messages(id));
        });

    [AvaloniaFact]
    public Task DesktopGoalContractDraftChangeRetiresApprovalEvenIfUndone() =>
        WithWindowAsync(async (window, provider) =>
        {
            var id = window.Host.CreateInteractiveChat().Id;
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            int calls = 0;
            provider.ObserveInput = (_, _) => { calls++; return Task.CompletedTask; };
            chat.Draft = "/goal draft Inspect the manifest";
            var pending = window.SendAsync();
            var send = await ContractSheet(window, pending, "Review goal draft");
            chat.Draft = "I changed my mind";
            chat.Draft = "/goal draft Inspect the manifest";
            if (send.IsVisible) Click(send.Accept);
            await pending.WaitAsync(Token);
            Assert.Equal(0, calls);
            Assert.Null(window.Host.CurrentGoal(id));
            Assert.Empty(window.Host.Store.Messages(id));
        });
}
