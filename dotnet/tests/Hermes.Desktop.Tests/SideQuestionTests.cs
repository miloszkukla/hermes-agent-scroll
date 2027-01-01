using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.Gateway;
using Hermes.Server;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private const string SideAnswer = "Use Release for the packaged build. The current task can keep running.";

    private static bool InspectorShows(MainWindow window, string value)
    {
        window.UpdateLayout();
        return window.Inspector.GetVisualDescendants().OfType<TextBlock>()
            .Any(b => b.IsEffectivelyVisible && b.Text?.Contains(value, StringComparison.OrdinalIgnoreCase) == true);
    }

    [AvaloniaFact]
    public Task SideQuestionDuringStreamingPreservesMainTurnAndQueuedDraft() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "Pause while packaging the release";
        var main = window.SendAsync();
        try
        {
            await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await UntilAsync(() => chat.CanSteer, "Main turn did not commit.");
            var id = chat.Id!;
            var messages = window.Host.Store.Messages(id);
            chat.Draft = "Prepare the checklist";
            await window.QueueLocalDraftAsync(chat);
            window.Chat.Composer.Focus();
            window.KeyTextInput("/btw Which build configuration should I use?");
            Assert.Equal("Run", window.Chat.SteerButton.Content);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            var prompt = await provider.SideStarted.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.Contains("Which build configuration should I use?", prompt);
            Assert.DoesNotContain("Prepare the checklist", prompt);
            Assert.DoesNotContain("In progress", prompt);
            await UntilAsync(() => InspectorShows(window, SideAnswer), "Missing independent answer.");
            Assert.True(chat.Busy);
            Assert.Empty(chat.Draft);
            Assert.Null(chat.FollowUp);
            Assert.Equal("Prepare the checklist", Assert.Single(chat.LocalQueue).Text);
            Assert.Equal(messages.Select(m => m.Content), window.Host.Store.Messages(id).Select(m => m.Content));
            Assert.Equal(1, provider.SideCount);
            chat.Draft = "Keep this next question";
            Frame(window, "side-question");
            Click(Assert.Single(WorkerControls(window, "Close")));
            Assert.False(window.Inspector.IsVisible);
            Assert.Equal("Keep this next question", chat.Draft);
            Assert.True(chat.Busy);
        }
        finally
        {
            provider.Finish.TrySetResult();
            await main.WaitAsync(TimeSpan.FromSeconds(25), Token);
        }
        Assert.Equal("Keep this next question", chat.Draft);
        Assert.DoesNotContain(window.Host.Store.Messages(chat.Id!), m => m.Content.Contains("Which build") || m.Content == SideAnswer);
    });

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SideQuestionCancellationNeverStopsParentOrLeaksIntoANewChat(bool navigate) =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "Pause to check a detail";
            var main = window.SendAsync();
            try
            {
                await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
                await UntilAsync(() => chat.CanSteer, "Parent turn was not ready.");
                provider.WaitForSide = true;
                chat.Draft = "/btw Check pricing";
                await window.SteerAsync();
                await provider.SideStarted.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
                await UntilAsync(() => chat.Draft == "", "Question did not leave the editor.");
                chat.Draft = "/btw Do not send twice";
                await window.SendAsync();
                Assert.Equal("/btw Do not send twice", chat.Draft);
                if (navigate) await window.FreshAsync();
                else Click(Assert.Single(WorkerControls(window, "Cancel question")));
                await provider.SideCancelled.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
                Assert.Equal(1, provider.SideCount);
                Assert.True(chat.Busy);
                Assert.Empty(chat.LocalQueue);
                Assert.False(window.Host.Store.Get(chat.Id!)!.Draft.Contains("btw", StringComparison.Ordinal));
                if (navigate)
                {
                    Assert.NotSame(chat, window.CurrentChat);
                    Assert.False(window.Inspector.IsVisible);
                }
                else
                {
                    await UntilAsync(() => InspectorShows(window, "Side question cancelled"), "No side cancellation feedback.");
                    Assert.Equal("/btw Do not send twice", chat.Draft);
                }
            }
            finally
            {
                provider.Finish.TrySetResult();
                await main.WaitAsync(TimeSpan.FromSeconds(25), Token);
            }
            Assert.Equal("Finished", chat.Items.Last().Text);
            Assert.DoesNotContain(window.CurrentChat.Items, item => item.Text == SideAnswer);
        });

    [AvaloniaFact]
    public Task SideQuestionGuardsPreserveFilesAndBlockPausedOrChangedRoutes() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "/btw Empty chat";
        await window.SendAsync();
        Assert.Null(chat.Id);
        Assert.Empty(window.Host.Store.List());
        chat.Draft = "First turn";
        await window.SendAsync();
        chat.Draft = "/btw Can I use this file?";
        chat.Files.Add(DraftImage);
        await window.SendAsync();
        Assert.Contains("text only", chat.Warning);
        Assert.Same(DraftImage, Assert.Single(chat.Files));
        Assert.False(window.Inspector.IsVisible);
        chat.Files.Clear();
        chat.Draft = "/btw @file:release.md";
        await window.SendAsync();
        Assert.True(InspectorShows(window, "without file references"));
        chat.Draft = "/btw What is still pending?";
        window.Host.Pause.Engage("Reviewing");
        await window.SendAsync();
        Assert.True(InspectorShows(window, "paused"));
        window.Host.Pause.Resume();
        window.Host.Configure(window.Host.Settings with { BaseUrl = "http://127.0.0.1:51312/v1" });
        await window.SendAsync();
        Assert.True(InspectorShows(window, "Review the provider"));
        Assert.Equal("/btw What is still pending?", chat.Draft);
        Assert.Equal(0, provider.SideCount);
        Assert.Equal(2, window.Host.Store.Messages(chat.Id!).Count(m => m.Role is "user" or "assistant"));
    });

    [AvaloniaFact]
    public Task SideQuestionUsesTheMountedOwnerDuringStreaming() => WithWindowAsync(async (window, local) =>
    {
        var provider = new FixtureProvider();
        using var remote = new AgentHost(new Profile(window.Host.Profile.Root, "api"), _ => provider);
        remote.Configure(new Preferences { Model = "server-fixture" });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        string key = Guid.NewGuid().ToString("N");
        var server = HermesApi.RunCoreAsync(remote, key, 0, stop.Token, started: uri => ready.TrySetResult(uri));
        try
        {
            if (await Task.WhenAny(ready.Task, server).WaitAsync(TimeSpan.FromSeconds(30), Token) == server)
                await server;
            var client = new GatewayClient();
            await client.ConnectNativeAsync(await ready.Task.WaitAsync(Token), key, Token);
            Assert.True(client.PrivateSideReplies);
            await window.UseGatewayAsync(client);
            var chat = window.CurrentChat;
            chat.Draft = "Pause on the owner";
            await window.SendAsync();
            await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await UntilAsync(() => chat.CanSteer && chat.Items.Count > 0, "Session did not start.");
            var pending = Assert.Single(chat.Pending);
            Assert.Equal("Pause on the owner", pending.Text);
            chat.Draft = "/btw Where is the build?";
            await window.SendAsync();
            await UntilAsync(() => InspectorShows(window, SideAnswer), "No answer from the mounted gateway.");
            Assert.True(chat.Busy);
            Assert.Empty(chat.Draft);
            Assert.Equal(pending.AdmissionId, Assert.Single(chat.Pending).AdmissionId);
            Assert.Equal("started", chat.Pending[0].Status);
            Assert.Equal(1, provider.SideCount);
            Assert.Equal(0, local.SideCount);
            Assert.Empty(window.Host.Store.List());
            provider.Finish.TrySetResult();
            await UntilAsync(() => !chat.Busy && !chat.Submitting, "Parent did not finish.");
            Assert.Equal(2, chat.Items.Count);
            Assert.Equal("Finished", chat.Items.Last().Text);
            Assert.DoesNotContain(remote.Store.Messages(chat.Id!), m => m.Content.Contains("Where is the build?") || m.Content == SideAnswer);
        }
        finally
        {
            provider.Finish.TrySetResult();
            await stop.CancelAsync();
            await server.WaitAsync(TimeSpan.FromSeconds(25), Token);
        }
    });

    [AvaloniaFact]
    public Task ExplicitStopCommandCanReachAnActiveTurn() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "Pause to exercise slash stop";
        var sending = window.SendAsync();
        await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        chat.Draft = "/stop invalid";
        await window.SendAsync();
        Assert.True(chat.Busy);
        Assert.Equal("/stop invalid", chat.Draft);
        chat.Draft = "/stop";
        await window.SendAsync();
        await sending.WaitAsync(TimeSpan.FromSeconds(25), Token);
        Assert.False(chat.Busy);
        Assert.Empty(chat.Draft);
        Assert.Equal("Stopped.", chat.Warning);
        Assert.Empty(chat.LocalQueue);
    });
}
