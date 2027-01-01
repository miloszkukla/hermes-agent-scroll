using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Gateway;
using Hermes.Server;
using Hermes.Storage;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData(SideJobKind.Background)]
    [InlineData(SideJobKind.Review)]
    public Task DesktopBackgroundPanelCanStopTheSelectedTaskFromAnotherClient(SideJobKind kind) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "Summarize the release";
            await window.SendAsync();
            var id = chat.Id!;
            var provider = new FixtureProvider { WaitForBackground = true };
            using var owner = new AgentHost(window.Host.Profile, _ => provider);
            var handle = await owner.StartSideJobAsync(id, kind, "Review the release",
                (_, _) => Task.FromResult(true), Token);
            Assert.NotNull(handle);
            await provider.BackgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            chat.Draft = "/bg";
            await window.SendAsync();
            Button? Stop() => window.Inspector.GetVisualDescendants().OfType<Button>()
                .SingleOrDefault(button => button.Content as string == "Stop task");
            await UntilAsync(() => Stop() != null, "A running task from a different client had no stop control.");
            Click(Stop()!);
            Assert.Equal(SideJobStatus.Cancelled, (await handle.Completion.WaitAsync(TimeSpan.FromSeconds(20), Token)).Status);
            await UntilAsync(() => Stop() == null, "Stop remained available for a settled task.");
            Assert.Null(window.Host.Store.SideJob(id, handle.Id)!.Summary);
            Assert.False(owner.TryStopSideJob(id, handle.Id));
            provider.ReleaseBackground.TrySetResult();
        }, ConfigureProject);

    [AvaloniaFact]
    public Task DesktopBackgroundTasksHaveIndependentAdmissionQueueAndCompletion() =>
        WithWindowAsync(async (window, provider) =>
        {
            provider.WaitForBackground = true;
            var chat = window.CurrentChat;
            chat.Draft = "Pause until background tasks are ready";
            var foreground = window.SendAsync();
            await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await UntilAsync(() => chat.CanSteer, "The parent was not ready.");
            var id = chat.Id!;
            chat.Draft = "/q Follow up in the foreground";
            await window.SendAsync();
            var queued = Assert.Single(chat.LocalQueue);
            chat.Draft = "/bg Check startup measurements";
            var start = window.SendAsync();
            var consent = await ModalAsync(window);
            Assert.Equal("Start background task · Hermes", consent.Title);
            Assert.False(provider.BackgroundStarted.Task.IsCompleted);
            Assert.Empty(window.Host.Store.SideJobs(id));
            Assert.Contains("read_file", Assert.Single(consent.GetVisualDescendants().OfType<SelectableTextBlock>()).Text);
            Frame(consent, "background-consent");
            Click(consent.Accept);
            await start.WaitAsync(TimeSpan.FromSeconds(20), Token);
            Assert.Null(chat.Warning);
            Assert.Empty(chat.Draft);
            Assert.Equal("Check startup measurements", await provider.BackgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Token));
            var job = Assert.Single(window.Host.Store.SideJobs(id));
            Assert.Equal(SideJobKind.Background, job.Kind);
            Assert.True(chat.Busy);
            Assert.Equal(queued.Id, Assert.Single(chat.LocalQueue).Id);
            Assert.NotNull(chat.QueuePermit);
            await UntilAsync(() => InspectorShows(window, "RUNNING"), "The running job did not appear in the panel.");
            Frame(window, "background-live");
            provider.Finish.TrySetResult();
            await foreground.WaitAsync(TimeSpan.FromSeconds(30), Token);
            Assert.False(chat.Busy);
            Assert.Empty(chat.LocalQueue);
            Assert.Equal(SideJobStatus.Running, window.Host.Store.SideJob(id, job.Id)!.Status);
            chat.Draft = "Unsent next prompt";
            provider.ReleaseBackground.TrySetResult();
            await UntilAsync(() => InspectorShows(window, "One finding about the startup test."), "No receipt appeared.");
            Assert.Equal("Unsent next prompt", chat.Draft);
            var messages = window.Host.Store.Messages(id);
            Assert.Equal(2, messages.Count(row => row.Role == "user"));
            Assert.Contains(messages, row => row.Content == "Follow up in the foreground");
            Assert.DoesNotContain(messages, row => row.Content.Contains("startup", StringComparison.Ordinal));
            Assert.Equal(SideJobStatus.Completed, window.Host.Store.SideJob(id, job.Id)!.Status);
            Frame(window, "background-result");
            await window.FreshAsync();
            await window.OpenAsync(id);
            window.CurrentChat.Draft = "/bg --show " + job.Id;
            await window.SendAsync();
            await UntilAsync(() => InspectorShows(window, "One finding about the startup test."), "The saved result was lost.");
        }, ConfigureProject);

    [AvaloniaFact]
    public Task DesktopBackgroundReviewUsesCommittedEvidenceAndMayBeStoppedIndependently() =>
        WithWindowAsync(async (window, provider) =>
        {
            provider.WaitForBackground = true;
            var chat = window.CurrentChat;
            chat.Draft = "Evaluate the report";
            await window.SendAsync();
            var id = chat.Id!;
            int messages = chat.Items.Count;
            chat.Draft = "/review Compare startup costs";
            var start = window.SendAsync();
            var approval = await ModalAsync(window);
            Assert.Equal("Review recent work · Hermes", approval.Title);
            string details = Assert.Single(approval.GetVisualDescendants().OfType<SelectableTextBlock>()).Text!;
            Assert.Contains("Evaluate the report", details);
            Assert.Contains("Compare startup costs", details);
            Click(approval.Accept);
            await start;
            Assert.Contains("Evaluate the report", await provider.BackgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(15), Token));
            var job = Assert.Single(window.Host.Store.SideJobs(id));
            Assert.Equal(SideJobKind.Review, job.Kind);
            Assert.Equal(messages, chat.Items.Count);
            chat.Draft = "Pause in the foreground";
            var parent = window.SendAsync();
            await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(20), Token);
            chat.Draft = "/bg --stop " + job.Id;
            await window.SendAsync();
            Assert.Null(chat.Warning);
            await UntilAsync(() => window.Host.Store.SideJob(id, job.Id)?.Status == SideJobStatus.Cancelled, "Review did not stop.");
            Assert.True(chat.Busy);
            Assert.False(chat.Turn!.IsCancellationRequested);
            provider.Finish.TrySetResult();
            await parent;
            Assert.DoesNotContain(window.Host.Store.Messages(id), m => m.Content.Contains("Compare startup costs"));
        }, ConfigureProject);

    [AvaloniaFact]
    public Task DesktopBackgroundDeclineAndStaleConsentPreserveDraftAndNeverSubmit() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "/background Look up the tests";
            var start = window.SendAsync();
            Click((await ModalAsync(window)).Cancel);
            await start;
            Assert.Equal("/background Look up the tests", chat.Draft);
            Assert.False(provider.BackgroundStarted.Task.IsCompleted);
            Assert.Empty(window.Host.Store.SideJobs(chat.Id!));
            Assert.Empty(window.Host.Store.Get(chat.Id!)!.Draft);
            start = window.SendAsync();
            var approval = await ModalAsync(window);
            chat.Draft = "/bg A different task";
            Click(approval.Accept);
            await start;
            Assert.False(provider.BackgroundStarted.Task.IsCompleted);
            Assert.Empty(window.Host.Store.SideJobs(chat.Id!));
            Assert.Equal("/bg A different task", chat.Draft);
            chat.Files.Add(DraftImage);
            await window.SendAsync();
            Assert.Contains("text-only", chat.Warning);
            Assert.Same(DraftImage, Assert.Single(chat.Files));
            chat.Files.Clear();
            window.Host.Pause.Engage("hold");
            await window.SendAsync();
            Assert.Contains("paused", chat.Warning);
            Assert.Empty(window.Host.Store.SideJobs(chat.Id!));
        }, ConfigureProject);

    [AvaloniaFact]
    public Task DesktopBackgroundCompletionStaysWithTheOriginalChatAcrossNavigation() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            provider.WaitForBackground = true;
            chat.Draft = "/bg Measure cold startup";
            var start = window.SendAsync();
            Click((await ModalAsync(window)).Accept);
            await start;
            string id = chat.Id!;
            await provider.BackgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => window.SwitchProfileAsync("elsewhere"));
            await using var other = new GatewayClient();
            await Assert.ThrowsAsync<InvalidOperationException>(() => window.UseGatewayAsync(other));
            await window.FreshAsync();
            var next = window.CurrentChat;
            next.Draft = "My unrelated question";
            provider.ReleaseBackground.TrySetResult();
            await UntilAsync(() => window.Host.Store.SideJobs(id).Single().Status == SideJobStatus.Completed, "Job not settled.");
            Assert.Null(next.BackgroundLabel);
            Assert.Equal("My unrelated question", next.Draft);
            Assert.False(window.Inspector.IsVisible);
            await window.OpenAsync(id);
            await UntilAsync(() => window.CurrentChat.BackgroundLabel?.Contains("Complete") == true, "No completion badge.");
            window.CurrentChat.Draft = "/bg";
            await window.SendAsync();
            await UntilAsync(() => InspectorShows(window, "One finding"), "Result did not reopen.");
        }, ConfigureProject);

    [AvaloniaFact]
    public Task DesktopBackgroundNativeGatewayRunsUnderTheReviewedOwner() => WithWindowAsync(async (window, local) =>
    {
        var provider = new FixtureProvider { WaitForBackground = true };
        var root = window.Host.Profile.Root;
        using var remote = new AgentHost(new Profile(root, "background"), _ => provider);
        string project = Directory.CreateDirectory(Path.Combine(root, "gateway-project")).FullName;
        remote.Configure(new Preferences { Model = "server-fixture", Workspace = project });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        string key = Guid.NewGuid().ToString("N");
        var server = HermesApi.RunCoreAsync(remote, key, 0, stop.Token, approvedWorkspace: project,
            started: uri => ready.TrySetResult(uri), allowBackground: true);
        try
        {
            if (await Task.WhenAny(ready.Task, server).WaitAsync(TimeSpan.FromSeconds(30), Token) == server)
                await server;
            var client = new GatewayClient();
            await client.ConnectNativeAsync(await ready.Task.WaitAsync(Token), key, Token);
            await window.UseGatewayAsync(client);
            var chat = window.CurrentChat;
            chat.Draft = "Discuss a proposed patch";
            await window.SendAsync();
            await UntilAsync(() => chat.Items.Count > 1 && !chat.Busy, "No committed conversation.");
            string id = chat.Id!;
            int count = remote.Store.Messages(id).Count;
            string keyInMemory = Guid.NewGuid().ToString("N");
            window.Host.ConfigureTemporary(window.Host.Settings, keyInMemory);
            chat.Draft = "/bg Check " + keyInMemory;
            await window.SendAsync().WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Contains("sensitive", chat.Warning);
            Assert.DoesNotContain(keyInMemory, chat.Warning);
            Assert.False(provider.BackgroundStarted.Task.IsCompleted);
            chat.Draft = "/review Check tests";
            var start = window.SendAsync();
            var consent = await ModalAsync(window);
            Assert.Contains("gateway-project", Assert.Single(consent.GetVisualDescendants().OfType<SelectableTextBlock>()).Text);
            Click(consent.Accept);
            await start;
            Assert.Null(chat.Warning);
            await UntilAsync(() => InspectorShows(window, "Private gateway reply"), "No connected job.");
            Assert.Contains("Discuss a proposed patch", await provider.BackgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(20), Token));
            Assert.False(local.BackgroundStarted.Task.IsCompleted);
            provider.ReleaseBackground.TrySetResult();
            await UntilAsync(() => InspectorShows(window, "One finding"), "The owner did not deliver the review.");
            Assert.Equal(count, remote.Store.Messages(id).Count);
            Assert.False(chat.Busy);
            stop.Cancel();
            await UntilAsync(() => !window.Inspector.IsVisible, "A previous connection's reply is still on screen.");
            Assert.Null(window.Inspector.Child);
        }
        finally
        {
            provider.ReleaseBackground.TrySetResult();
            stop.Cancel();
            await server.WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
    });
}
