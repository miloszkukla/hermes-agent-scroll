using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Storage;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task DesktopMcpPickerDoesNotSaveWhenAnotherClientStartsWorkDuringTheReview() =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "Collect test evidence";
            await window.SendAsync();
            var id = chat.Id!;
            var provider = new FixtureProvider { WaitForBackground = true };
            using var owner = new AgentHost(window.Host.Profile, _ => provider);
            var file = Path.Combine(window.Host.Profile.Home, "mcp.json");
            File.WriteAllText(file, PickerJson);
            var (pending, picker) = await OpenPickerAsync(window);
            Click(ButtonNamed(picker, "Enable"));
            var review = await ChildEditorAsync(picker, "Review MCP changes");
            var handle = await owner.StartSideJobAsync(id, SideJobKind.Background, "Review the evidence",
                (_, _) => Task.FromResult(true), Token);
            Assert.NotNull(handle);
            try
            {
                await provider.BackgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
                Click(review.Accept);
                await pending.WaitAsync(TimeSpan.FromSeconds(10), Token);
                Assert.Equal(PickerJson, File.ReadAllText(file));
                Assert.False(window.Host.ChatInUse(id));
                Assert.Equal(SideJobStatus.Running, window.Host.Store.SideJob(id, handle.Id)!.Status);
            }
            finally { provider.ReleaseBackground.TrySetResult(); }
            Assert.Equal(SideJobStatus.Completed, (await handle.Completion.WaitAsync(Token)).Status);
        }, ConfigureProject);

    [AvaloniaFact]
    public Task DesktopMcpPickerAlsoChecksWorkOwnedByAnotherClientOnTheSameChat() =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "Collect test evidence";
            await window.SendAsync();
            var id = chat.Id!;
            var provider = new FixtureProvider { WaitForBackground = true };
            using var owner = new AgentHost(window.Host.Profile, _ => provider);
            var handle = await owner.StartSideJobAsync(id, SideJobKind.Background, "Review the evidence",
                (_, _) => Task.FromResult(true), Token);
            Assert.NotNull(handle);
            try
            {
                await provider.BackgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
                Assert.False(chat.Busy);
                Assert.False(window.Host.ChatInUse(id));
                chat.Draft = "/mcp manage";
                await window.SendAsync().WaitAsync(TimeSpan.FromSeconds(10), Token);
                Assert.Empty(window.OwnedWindows);
                Assert.True(chat.HasWarning);
                Assert.Equal(SideJobStatus.Running, window.Host.Store.SideJob(id, handle.Id)!.Status);
            }
            finally { provider.ReleaseBackground.TrySetResult(); }
            Assert.Equal(SideJobStatus.Completed, (await handle.Completion.WaitAsync(Token)).Status);
            var (pending, picker) = await OpenPickerAsync(window);
            Click(picker.Cancel);
            await pending.WaitAsync(Token);
        }, ConfigureProject);

    [AvaloniaTheory]
    [InlineData("/bg", false)]
    [InlineData("/bg", true)]
    [InlineData("/review", true)]
    public Task DesktopMcpPickerRequiresBackgroundTasksToFinishEvenWithPanelClosed(string command, bool close) =>
        WithWindowAsync(async (window, provider) =>
        {
            var fixture = new PickerFixture();
            window.McpOpener = fixture.OpenAsync;
            provider.WaitForBackground = true;
            var chat = window.CurrentChat;
            chat.Draft = "Collect test evidence";
            await window.SendAsync();
            var id = chat.Id!;
            try
            {
                chat.Draft = command + " Review the logs";
                var start = window.SendAsync();
                Click((await ModalAsync(window)).Accept);
                await start.WaitAsync(Token);
                await provider.BackgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
                await UntilAsync(() => InspectorShows(window, "RUNNING"), "A background task must be active.");
                if (close) Click(Assert.Single(WorkerControls(window, "Close")));
                Assert.False(chat.Busy);
                chat.Draft = "/mcp manage";
                await window.SendAsync().WaitAsync(TimeSpan.FromSeconds(10), Token);
                Assert.Equal(0, fixture.Opens);
                Assert.Contains("background tasks", chat.Warning);
                Assert.Equal("/mcp manage", chat.Draft);
                Assert.Equal(SideJobStatus.Running, Assert.Single(window.Host.Store.SideJobs(id)).Status);
            }
            finally { provider.ReleaseBackground.TrySetResult(); }
            await UntilAsync(() => chat.BackgroundLabel?.EndsWith("· Complete", StringComparison.Ordinal) == true,
                "The background task did not finish.");
            var (pending, picker) = await OpenPickerAsync(window, fixture);
            Click(picker.Cancel);
            await pending.WaitAsync(Token);
            Assert.Equal(1, fixture.Opens);
        }, ConfigureProject);

    [AvaloniaFact]
    public Task DesktopMcpPickerWaitsForSideAnswerAndLeavesUnsentQuestionAlone() =>
        WithWindowAsync(async (window, provider) =>
        {
            var fixture = new PickerFixture();
            window.McpOpener = fixture.OpenAsync;
            var chat = window.CurrentChat;
            chat.Draft = "Gather details";
            await window.SendAsync();
            provider.WaitForSide = true;
            chat.Draft = "/btw Which build?";
            await window.SendAsync();
            await provider.SideStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await UntilAsync(() => chat.Draft == "", "Question did not leave the editor.");
            chat.Draft = "/mcp manage";
            await window.SendAsync().WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Contains("side questions", chat.Warning);
            Assert.Equal(0, fixture.Opens);
            Assert.Equal("/mcp manage", chat.Draft);
            provider.Finish.TrySetResult();
            await UntilAsync(() => InspectorShows(window, SideAnswer), "The side question did not finish.");
            var input = Assert.Single(window.Inspector.GetVisualDescendants().OfType<TextBox>(),
                t => t.PlaceholderText == "Ask about the conversation so far");
            input.Text = "Unsent next question";
            var (pending, picker) = await OpenPickerAsync(window, fixture);
            Click(ButtonNamed(picker, "Enable"));
            Click((await ChildEditorAsync(picker, "Review MCP changes")).Accept);
            await pending.WaitAsync(Token);
            Assert.True(fixture.Enabled);
            Assert.True(input.IsEffectivelyVisible);
            Assert.Equal("Unsent next question", input.Text);
            Assert.Equal(1, provider.SideCount);
        });
}
