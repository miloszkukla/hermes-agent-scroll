using Avalonia.Headless.XUnit;
using Hermes.Application;
using Hermes.Gateway;
using Hermes.Server;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DesktopQueueSerializesPendingAutosaveWithoutOverwritingAnotherClient(bool anotherClient) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateChat(workspace: host.Settings.Workspace).Id;
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            chat.Draft = "Queue this message";
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.SavingInput = pending.Task;
            try
            {
                var navigation = window.FreshAsync();
                Assert.False(navigation.IsCompleted);
                Assert.Empty(host.Store.Get(id)!.Draft);
                var item = host.Store.EnqueueInput(id, chat.Draft, [], "", []);
                chat.SavedText = "";
                chat.Draft = "The next unsent message";
                if (anotherClient) Assert.True(host.Store.TrySaveDraft(id, "", "Other editor"));
                pending.SetResult();
                if (anotherClient)
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(() => navigation);
                    Assert.True(chat.DraftConflict);
                    Assert.Equal("Other editor", host.Store.Get(id)!.Draft);
                    Assert.Equal("The next unsent message", chat.Draft);
                    chat.SavedText = chat.Draft = "Other editor";
                    chat.DraftConflict = false;
                }
                else
                {
                    await navigation;
                    Assert.Equal("The next unsent message", host.Store.Get(id)!.Draft);
                }
                Assert.Equal(item.Id, Assert.Single(host.Store.QueuedInputs(id)).Id);
            }
            finally
            {
                pending.TrySetResult();
                chat.SavingInput = null;
            }
        });

    [AvaloniaFact]
    public Task DesktopQueueAliasesSendLiteralTextAndSeparateSteeringFromNextTurn() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "/q add /stop";
            await window.SendAsync();
            Assert.Equal("/stop", Assert.Single(chat.Items, m => m.IsUser).Text);
            chat.Draft = "/s Do not redirect this";
            await window.SendAsync();
            Assert.Contains("no active turn", chat.Warning);
            Assert.Equal("/s Do not redirect this", chat.Draft);
            chat.Draft = "Pause during the initial response";
            var turn = window.SendAsync();
            await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await UntilAsync(() => chat.CanSteer, "Parent turn was not ready.");
            chat.Draft = "/queue clear the logs";
            await window.SendAsync();
            Assert.Equal("clear the logs", Assert.Single(chat.LocalQueue).Text);
            chat.Draft = "/q list";
            await window.SendAsync();
            Assert.True(InspectorShows(window, "clear the logs"));
            Assert.NotNull(chat.QueuePermit);
            chat.Draft = "/s focus on deployment";
            var steer = window.SendAsync();
            await UntilAsync(() => chat.FollowUp != null, "Steering did not reach the active turn.");
            provider.Finish.TrySetResult();
            await Task.WhenAll(turn, steer).WaitAsync(TimeSpan.FromSeconds(30), Token);
            Assert.Null(chat.Warning);
            Assert.Empty(chat.LocalQueue);
            Assert.True(InspectorShows(window, "No messages waiting."));
            Assert.False(InspectorShows(window, "clear the logs"));
            Assert.Equal(["/stop", "Pause during the initial response", "focus on deployment", "clear the logs"],
                window.Host.Store.Messages(chat.Id!).Where(m => m.Role == "user").Select(m => m.Content));
        });

    [AvaloniaFact]
    public Task QueueCommandEditPreservesFrozenFilesAndRequiresReviewToDrain() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "Pause for a queue review";
            var turn = window.SendAsync();
            await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await UntilAsync(() => chat.CanSteer, "Parent turn did not commit.");
            chat.Draft = "/q add " + RefDraft;
            chat.Files.Add(DraftImage);
            var adding = window.SendAsync();
            var preview = await ModalAsync(window);
            Assert.Contains("Approved excerpt", ReviewedText(preview));
            Click(preview.Accept);
            await adding;
            var first = Assert.Single(chat.LocalQueue);
            var id = chat.Id!;
            File.WriteAllText(Path.Combine(chat.Workspace!, "release notes.md"), "Changed outside the app");
            chat.Draft = "/q Write release notes";
            await window.SendAsync();
            chat.Draft = "/q edit 1 Explain this excerpt";
            await window.SendAsync();
            Assert.Null(chat.Warning);
            Assert.Null(chat.QueuePermit);
            var updated = chat.LocalQueue[0];
            Assert.NotEqual(first.Id, updated.Id);
            Assert.Contains("Explain this excerpt", updated.Text);
            Assert.Contains("Approved excerpt", updated.Text);
            Assert.DoesNotContain("Changed outside", updated.Text);
            Assert.Equal(DraftImage, Assert.Single(window.Host.Store.QueuedMessage(id, updated.Id).Attachments!));
            chat.Draft = "/q move 1 2";
            await window.SendAsync();
            Assert.Equal("Write release notes", chat.LocalQueue[0].Text);
            Assert.Equal(updated.Id, chat.LocalQueue[1].Id);
            Assert.Equal("Held · 2", chat.QueueLabel);
            Frame(window, "queue-commands");
            provider.Finish.TrySetResult();
            await turn;
            Assert.Single(window.Host.Store.Messages(id), m => m.Role == "user");
            chat.Draft = "/q drain";
            var draining = window.SendAsync();
            var consent = await ModalAsync(window);
            Assert.Equal("Resume queue", consent.Accept.Content);
            Click(consent.Accept);
            await draining.WaitAsync(TimeSpan.FromSeconds(30), Token);
            Assert.Null(chat.Warning);
            Assert.Empty(chat.LocalQueue);
            Assert.True(InspectorShows(window, "No messages waiting."));
            Assert.False(InspectorShows(window, "ON HOLD"));
            var messages = window.Host.Store.Messages(id).Where(m => m.Role == "user").ToArray();
            Assert.Equal(3, messages.Length);
            Assert.Equal("Write release notes", messages[1].Content);
            Assert.Equal(updated.Text, messages[2].Content);
            Assert.Equal(DraftImage, Assert.Single(messages[2].Attachments!));
        }, ConfigureReferences);

    [AvaloniaFact]
    public Task QueueCommandExternalReorderingInvalidatesApprovalAndStaleClear() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "Pause for a second window";
            var turn = window.SendAsync();
            await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await UntilAsync(() => chat.CanSteer, "Parent turn did not commit.");
            var id = chat.Id!;
            foreach (var prompt in new[] { "First", "Second" })
            {
                chat.Draft = "/q " + prompt;
                await window.SendAsync();
            }
            Assert.NotNull(chat.QueuePermit);
            chat.Draft = "/q";
            await window.SendAsync();
            using var peer = new AgentHost(window.Host.Profile);
            var order = chat.LocalQueue.Select(item => item.Id).ToArray();
            peer.Store.MoveQueuedInput(id, order[1], 0, order);
            provider.Finish.TrySetResult();
            await turn;
            Assert.Equal("Held · 2", chat.QueueLabel);
            Assert.Single(peer.Store.Messages(id), m => m.Role == "user");
            Assert.Equal(["Second", "First"], chat.LocalQueue.Select(item => item.Text));
            Assert.True(InspectorShows(window, "queue changed"));
            chat.Draft = "/q edit 1 Should not be saved";
            await window.SendAsync();
            Assert.Contains("message numbers", chat.Warning);
            Assert.Equal(["Second", "First"], peer.Store.QueuedInputs(id).Select(item => item.Text));
            chat.Draft = "/q clear";
            var clearing = window.SendAsync();
            var confirm = await ModalAsync(window);
            peer.Store.EditQueuedInput(id, order[0], "A different task");
            Click(confirm.Accept);
            await clearing;
            Assert.Contains("changed", chat.Warning);
            Assert.Equal("/q clear", chat.Draft);
            Assert.Equal(["Second", "A different task"], peer.Store.QueuedInputs(id).Select(item => item.Text));
            clearing = window.SendAsync();
            Click((await ModalAsync(window)).Accept);
            await clearing;
            Assert.Empty(peer.Store.QueuedInputs(id));
            Assert.Empty(chat.Draft);
        });

    [AvaloniaFact]
    public Task QueueCommandsBoundToNativeOwnerCanMoveEditStopAndResume() => WithWindowAsync(async (window, _) =>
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
            await window.UseGatewayAsync(client);
            var chat = window.CurrentChat;
            chat.Draft = "Pause at the gateway";
            await window.SendAsync();
            await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await UntilAsync(() => chat.CanSteer && chat.Items.Count > 0, "Session did not start.");
            string[] Waiting() => chat.Pending.Where(p => p.Status == "queued" && !p.Steering).Select(p => p.Text).ToArray();
            async Task SubmitAsync(string command, params string[] expected)
            {
                chat.Draft = command;
                await window.SendAsync();
                Assert.Null(chat.Warning);
                Assert.Empty(chat.Draft);
                await UntilAsync(() => Waiting().SequenceEqual(expected), "Wrong pending order after " + command);
            }
            await SubmitAsync("/q alpha", "alpha");
            await SubmitAsync("/q beta", "alpha", "beta");
            await SubmitAsync("/queue edit 1 revised", "revised", "beta");
            await SubmitAsync("/queue move 2 1", "beta", "revised");
            await SubmitAsync("/q", "beta", "revised");
            Assert.True(InspectorShows(window, "revised"));
            chat.Draft = "/stop";
            await window.SendAsync();
            Assert.Empty(chat.Draft);
            await UntilAsync(() => !chat.Busy && chat.QueueHeld, "The stopped turn did not hold the queue.");
            Assert.Equal(["beta", "revised"], Waiting());
            chat.Draft = "/queue rm 2";
            var removing = window.SendAsync();
            Click((await ModalAsync(window)).Accept);
            await removing;
            await UntilAsync(() => Waiting().Length == 1, "The owner did not remove the reviewed message.");
            chat.Draft = "/q drain";
            var resuming = window.SendAsync();
            Click((await ModalAsync(window)).Accept);
            await resuming;
            await UntilAsync(() => !chat.Busy && !chat.QueueHeld && chat.Items.Any(m => m.Text == "beta"),
                "The owner did not resume the reviewed queue.");
            Assert.Empty(Waiting());
            Assert.DoesNotContain(remote.Store.Messages(chat.Id!), m => m.Content is "revised" or "alpha");
            Assert.Single(remote.Store.Messages(chat.Id!), m => m.Content == "beta");
            Assert.Empty(window.Host.Store.List());
        }
        finally
        {
            provider.Finish.TrySetResult();
            await stop.CancelAsync();
            await server.WaitAsync(TimeSpan.FromSeconds(25), Token);
        }
    });
}
