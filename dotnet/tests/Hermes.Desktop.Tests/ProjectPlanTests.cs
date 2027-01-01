using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DesktopProjectPlanReviewsExactMarkdownWithoutExecutingProjectChanges(bool accept) =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            var workspace = chat.Workspace!;
            provider.NextAction = new("disabled", "write_file", """{"path":"unrequested.md","content":"unexpected"}""");
            chat.Draft = "/plan Build a desktop client";
            var planning = window.SendAsync();
            var review = await ModalAsync(window);
            Assert.Equal("Review project plan · Hermes", review.Title);
            Assert.Equal("Save plan", review.Accept.Content);
            Assert.Equal("Preview only", review.Cancel.Content);
            Assert.Equal(FixtureProvider.Reply, Assert.Single(review.GetVisualDescendants().OfType<SelectableTextBlock>()).Text);
            Assert.True(chat.Busy);
            Assert.False(chat.CanSteer);
            Assert.Empty(Directory.GetFileSystemEntries(workspace));
            if (accept) Frame(review, "plan-approval");
            Click(accept ? review.Accept : review.Cancel);
            await planning.WaitAsync(TimeSpan.FromSeconds(30), Token);
            Assert.False(chat.Busy);
            Assert.Null(chat.Warning);
            Assert.Empty(chat.Draft);
            Assert.Empty(window.Host.Store.Get(chat.Id!)!.Draft);
            Assert.Empty(window.Host.Store.Messages(chat.Id!));
            Assert.Empty(chat.Items);
            Assert.True(InspectorShows(window, accept ? "PLAN SAVED" : "PREVIEW ONLY"));
            Assert.True(InspectorShows(window, "Next steps"));
            if (accept)
            {
                string saved = Assert.Single(Directory.GetFiles(workspace, "*.md", SearchOption.AllDirectories));
                Assert.Equal(Path.Combine(workspace, ".hermes", "plans"), Path.GetDirectoryName(saved));
                Assert.Equal(FixtureProvider.Reply, File.ReadAllText(saved));
                Assert.True(InspectorShows(window, saved));
                Frame(window, "project-plan");
            }
            else Assert.Empty(Directory.GetFileSystemEntries(workspace));
        }, ConfigureProject);

    [AvaloniaFact]
    public Task DesktopProjectPlanLeavesOrdinaryFileCheckpointsAndActivityIntact() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "Plan this release";
            await window.SendAsync();
            chat.Draft = "Write test note";
            var writing = window.SendAsync();
            Click((await ModalAsync(window)).Accept);
            await writing;
            var id = chat.Id!;
            var before = Assert.Single(window.Host.Checkpoints(id));
            int count = chat.Items.Count;
            chat.Draft = "/plan";
            var planning = window.SendAsync();
            Click((await ModalAsync(window)).Cancel);
            await planning;
            Assert.Null(chat.Warning);
            Assert.Equal(before, Assert.Single(window.Host.Checkpoints(id)));
            Assert.Equal(count, chat.Items.Count);
            Assert.Contains(window.Host.Activity(id).Plan, item => item.Content == "Publish the applications");
            chat.Draft = "/activity";
            await window.SendAsync();
            await UntilAsync(() => InspectorShows(window, "Publish the applications"), "The saved task list did not appear.");
            Assert.Equal("A local note", File.ReadAllText(Path.Combine(chat.Workspace!, "note.md")));
        }, ConfigureProject);

    [AvaloniaFact]
    public Task DesktopProjectPlanRejectsBusyTurnsAndKeepsDraftOnCancellation() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "/plan";
            await window.SendAsync();
            Assert.Null(chat.Id);
            Assert.Contains("task", chat.Warning);
            chat.Draft = "/plan Prepare the release";
            var planning = window.SendAsync();
            await ModalAsync(window);
            chat.Draft = "/plan Another plan";
            await window.SendAsync();
            Assert.Contains("current turn", chat.Warning);
            await window.StopAsync();
            await planning.WaitAsync(TimeSpan.FromSeconds(20), Token);
            Assert.Empty(Directory.GetFileSystemEntries(chat.Workspace!));
            Assert.Equal("/plan Another plan", chat.Draft);
            Assert.Empty(chat.Items);
            Assert.Contains("stopped", chat.Warning);
            Assert.False(chat.Busy);
        }, ConfigureProject);

    [AvaloniaFact]
    public Task DesktopProjectPlanReadOnlyDoesNotAskAndPausedWorkDoesNotRun() =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "/plan Add export";
            window.Host.Pause.Engage("operator");
            await window.SendAsync();
            Assert.Null(chat.Id);
            Assert.Equal("/plan Add export", chat.Draft);
            window.Host.Pause.Resume();
            window.Host.Configure(window.Host.Settings with { Access = AccessMode.ReadOnly });
            await window.SendAsync().WaitAsync(TimeSpan.FromSeconds(20), Token);
            Assert.Null(chat.Warning);
            Assert.True(InspectorShows(window, "PREVIEW ONLY"));
            Assert.Empty(Directory.GetFileSystemEntries(chat.Workspace!));
        }, ConfigureProject);
}
