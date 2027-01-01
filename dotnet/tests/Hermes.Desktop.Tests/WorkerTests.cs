using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.Gateway;
using Hermes.Server;
using Hermes.Storage;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static Button[] WorkerControls(MainWindow window, string name)
    {
        window.UpdateLayout();
        return window.Inspector.GetVisualDescendants().OfType<Button>()
            .Where(b => b.Content as string == name && b.IsEffectivelyVisible).ToArray();
    }

    private static async Task<Task> StartWorkersAsync(MainWindow window, FixtureProvider provider)
    {
        provider.NextAction = new("batch", "delegate_task", """
            {"tasks":[{"goal":"Pause first worker and check the test suite"},{"goal":"Pause second worker and review the release notes"}]}
            """);
        window.CurrentChat.Draft = "Review the release in parallel";
        var sending = window.SendAsync();
        var approval = await ModalAsync(window);
        Assert.Equal("Allow once", approval.Accept.Content);
        Click(approval.Accept);
        await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(25), Token);
        await UntilAsync(() => window.CurrentChat.HasWorkers, "No subagent notification.");
        Click(window.Chat.WorkerButton);
        await UntilAsync(() => WorkerControls(window, "Steer").Length == 2, "Two subagents should be ready.");
        return sending;
    }

    [AvaloniaFact]
    public Task LocalSubagentsCanBeDirectedAndStoppedIndividually() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        var sending = await StartWorkersAsync(window, provider);
        chat.Draft = "Keep this next question";
        var id = chat.Id!;
        var host = window.Host;
        var workers = host.Workers(id);
        Assert.Equal(2, workers.Count);
        Frame(window, "subagents");
        Click(WorkerControls(window, "Steer")[0]);
        var steer = await ModalAsync(window);
        var input = Assert.Single(steer.Form.Children.OfType<TextBox>());
        input.Text = " ";
        Click(steer.Accept);
        Assert.True(steer.Error.IsVisible);
        input.Text = "Emphasize missing coverage";
        Click(steer.Accept);
        await UntilAsync(() => host.Workers(id)[0].Activity.Any(a => a.Text.Contains("Guidance queued")),
            "The first worker did not accept guidance.");
        Click(WorkerControls(window, "Stop")[1]);
        var stop = await ModalAsync(window);
        Assert.Equal("Stop subagent", stop.Accept.Content);
        Click(stop.Cancel);
        Assert.All(host.Workers(id), item => Assert.Equal(WorkerState.Running, item.State));
        await UntilAsync(() => WorkerControls(window, "Stop").Count(b => b.IsEffectivelyEnabled) == 2,
            "The task controls stayed disabled after cancelling.");
        Click(WorkerControls(window, "Stop")[1]);
        Click((await ModalAsync(window)).Accept);
        await UntilAsync(() => host.Workers(id)[1].State == WorkerState.Cancelled, "Second worker is still running.");
        Assert.True(chat.Busy);
        Assert.Equal(WorkerState.Running, host.Workers(id)[0].State);
        provider.Finish.TrySetResult();
        await sending.WaitAsync(TimeSpan.FromSeconds(25), Token);
        Assert.Equal("Keep this next question", chat.Draft);
        Assert.Null(chat.Warning);
        Assert.DoesNotContain(host.Store.Messages(id), m => m.Content == input.Text);
        Assert.Equal(WorkerStatus.Completed, host.WorkerOutcome(id, workers[0].Id)!.Status);
        Assert.Equal(WorkerStatus.Cancelled, host.WorkerOutcome(id, workers[1].Id)!.Status);
        await UntilAsync(() => WorkerControls(window, "Stop").Length == 0, "Expired controls are still visible.");
        Assert.Empty(WorkerControls(window, "Steer"));
        Click(WorkerControls(window, "Details")[0]);
        var detail = await ModalAsync(window);
        Assert.Contains("Next steps", Assert.Single(detail.Form.Children.OfType<SelectableTextBlock>()).Text);
        Click(detail.Cancel);
        Assert.Equal(id, window.CurrentChat.Id);
    }, ConfigureProject);

    [AvaloniaFact]
    public Task SubagentGatewayViewsNeverSwitchToTheChildOrMutateTheParentDraft() =>
        WithWindowAsync(async (window, _) =>
        {
            var provider = new FixtureProvider();
            var workspace = Directory.CreateTempSubdirectory("HermesSubagentWorkspace-");
            using var remote = new AgentHost(new Profile(window.Host.Profile.Root, "api"), _ => provider);
            remote.Configure(new Preferences { Model = "server-fixture" });
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
            string key = Guid.NewGuid().ToString("N");
            var server = HermesApi.RunCoreAsync(remote, key, 0, stop.Token, approvedWorkspace: workspace.FullName,
                started: uri => ready.TrySetResult(uri), allowDelegation: true);
            try
            {
                if (await Task.WhenAny(ready.Task, server).WaitAsync(TimeSpan.FromSeconds(30), Token) == server)
                    await server;
                var client = new GatewayClient();
                await client.ConnectNativeAsync(await ready.Task.WaitAsync(Token), key, Token);
                await window.UseGatewayAsync(client);
                await (await StartWorkersAsync(window, provider)).WaitAsync(TimeSpan.FromSeconds(25), Token);
                var chat = window.CurrentChat;
                var id = chat.Id!;
                chat.Draft = "Reserved for the parent";
                Click(WorkerControls(window, "Live log")[0]);
                var log = await ModalAsync(window);
                Assert.DoesNotContain("Pause first", Assert.Single(log.Form.Children.OfType<SelectableTextBlock>()).Text);
                Click(log.Cancel);
                await UntilAsync(() => WorkerControls(window, "Stop").Count(b => b.IsEffectivelyEnabled) == 2,
                    "The task controls stayed disabled after closing the log.");
                Click(WorkerControls(window, "Stop")[1]);
                Click((await ModalAsync(window)).Accept);
                await UntilAsync(() => WorkerControls(window, "Steer").Length == 1, "The child was not stopped.");
                Assert.True(chat.Busy);
                provider.Finish.TrySetResult();
                await UntilAsync(() => !chat.Busy && !chat.Submitting, "Parent turn failed to settle.");
                await UntilAsync(() => WorkerControls(window, "Stop").Length == 0 &&
                    WorkerControls(window, "Transcript").Length == 2, "No saved outcomes.");
                Assert.Null(chat.Warning);
                Click(WorkerControls(window, "Transcript").Last());
                var transcript = await ModalAsync(window);
                Assert.Contains("Finished", Assert.Single(transcript.Form.Children.OfType<SelectableTextBlock>()).Text);
                Click(transcript.Cancel);
                Assert.Same(chat, window.CurrentChat);
                Assert.Equal(id, chat.Id);
                Assert.Equal("Reserved for the parent", chat.Draft);
                Assert.Empty(window.Host.Store.List());
            }
            finally
            {
                provider.Finish.TrySetResult();
                await stop.CancelAsync();
                await server.WaitAsync(TimeSpan.FromSeconds(25), Token);
                workspace.Delete(true);
            }
        });
}
