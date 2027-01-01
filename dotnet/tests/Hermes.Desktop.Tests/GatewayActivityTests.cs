using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.Gateway;
using Hermes.Server;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static Task WithGatewayWindowAsync(bool workspace,
        Func<MainWindow, GatewayClient, HttpClient, FixtureProvider, Task> test) =>
        WithWindowAsync(async (window, _) =>
        {
            var provider = new FixtureProvider();
            var root = window.Host.Profile.Root;
            using var remote = new AgentHost(new Profile(root, "gateway"), _ => provider);
            remote.Configure(new Preferences { Model = "server-fixture" });
            string? directory = workspace ? Directory.CreateDirectory(Path.Combine(root, "project")).FullName : null;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
            var key = Guid.NewGuid().ToString("N");
            var server = HermesApi.RunCoreAsync(remote, key, 0, stop.Token, directory, started: uri => ready.TrySetResult(uri));
            try
            {
                var origin = await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
                var client = new GatewayClient();
                await client.ConnectNativeAsync(origin, key, Token);
                await window.UseGatewayAsync(client);
                using var http = new HttpClient { BaseAddress = origin };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
                await test(window, client, http, provider);
            }
            finally
            {
                provider.Finish.TrySetResult();
                foreach (var sheet in window.OwnedWindows.OfType<Sheet>().ToList()) sheet.Close(false);
                await stop.CancelAsync();
                await server.WaitAsync(TimeSpan.FromSeconds(25), Token);
            }
        });

    [AvaloniaFact]
    public Task ActivityFollowsTheConnectedPlanAndRespectsAnExplicitClear() =>
        WithGatewayWindowAsync(true, async (window, client, _, provider) =>
        {
            var session = await client.CreateAsync(cancellationToken: Token);
            await window.OpenAsync(session.Id);
            var chat = window.CurrentChat;
            chat.Draft = "/activity";
            await window.SendAsync();
            bool Shows(string text) => window.Inspector.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == text);
            Frame(window, "gateway-empty-plan");
            Assert.True(Shows("No plan in this session."));
            chat.Draft = "Plan this release";
            await window.SendAsync();
            await UntilAsync(() => !chat.Busy && chat.RemotePlan?.Todos.Count == 3, "The gateway plan did not arrive.");
            Assert.True(Shows("Run the test suite"));
            Assert.False(Shows("Background commands"));
            Frame(window, "gateway-plan");
            await window.FreshAsync();
            Assert.Null(window.CurrentChat.RemotePlan);
            await window.OpenAsync(session.Id);
            await window.ShowActivityAsync();
            Assert.Equal(3, window.CurrentChat.RemotePlan?.Todos.Count);
            await UntilAsync(() => Shows("1 OF 3 COMPLETED"), "The restored plan did not render.");
            provider.NextAction = new("clear", "todo_list", """{"todos":[]}""");
            window.CurrentChat.Draft = "Clear the plan";
            await window.SendAsync();
            await UntilAsync(() => !window.CurrentChat.Busy && window.CurrentChat.RemotePlan?.Revision == 2,
                "The clear event did not arrive.");
            await UntilAsync(() => Shows("No plan in this session."), "The empty plan did not render.");
            Assert.False(Shows("Run the test suite"));
            Assert.Empty(window.Host.Store.List());
        });

    [AvaloniaFact]
    public Task RemoteInboxSharesReadStateAndOpensOnlyTheJobConversation() =>
        WithGatewayWindowAsync(false, async (window, client, http, _) =>
        {
            var local = window.Host.Routines.Create(new("Personal", "Do not show in the remote inbox", "every 2h"));
            await window.Host.Routines.RunNowAsync(local.Id, Token);
            using var creation = await http.PostAsJsonAsync("/api/jobs",
                new { name = "Release check", prompt = "Check the builds", schedule = "every 2h" }, Token);
            creation.EnsureSuccessStatusCode();
            var job = (await creation.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("job").GetProperty("id").GetString();
            using var run = await http.PostAsync($"/api/jobs/{job}/run", null, Token);
            run.EnsureSuccessStatusCode();
            var delivery = Assert.Single((await client.ListInboxAsync(cancellationToken: Token)).Items);
            Assert.True(delivery.Unread);
            window.CurrentChat.Draft = "/inbox";
            var reading = window.SendAsync();
            var inbox = await ModalAsync(window);
            bool Has(string action) => inbox.GetVisualDescendants().OfType<Button>().Any(b => b.Content as string == action && b.IsEffectivelyEnabled);
            await UntilAsync(() => Has("Mark read"), "The job did not appear in the gateway inbox.");
            Assert.True(window.InboxUnread.IsVisible);
            Assert.Equal("Gateway inbox · Hermes", inbox.Title);
            Assert.DoesNotContain(inbox.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == "Personal");
            Frame(inbox, "gateway-inbox");
            Click(ButtonNamed(inbox, "Mark read"));
            await UntilAsync(() => Has("Mark unread"), "The read flag did not change.");
            Assert.False(Assert.Single((await client.ListInboxAsync(cancellationToken: Token)).Items).Unread);
            Click(ButtonNamed(inbox, "Mark unread"));
            await UntilAsync(() => Has("Mark read"), "The unread flag did not change.");
            Click(ButtonNamed(inbox, "Open chat"));
            await reading;
            Assert.True(window.CurrentChat.Remote);
            Assert.Equal(delivery.SessionId, window.CurrentChat.Id);
            Assert.Contains(window.CurrentChat.Items, item => item.Text == FixtureProvider.Reply);
            Assert.Equal(0, (await client.ListInboxAsync(cancellationToken: Token)).UnreadCount);
            Assert.Equal(1, window.Host.Routines.UnreadCount());
        });

    [AvaloniaFact]
    public Task WorkspaceGatewayWithoutInboxReportsTheLimitationAndKeepsTheDraft() =>
        WithGatewayWindowAsync(true, async (window, _, _, _) =>
        {
            window.CurrentChat.Draft = "My draft";
            var opening = window.InboxAsync();
            var inbox = await ModalAsync(window);
            await UntilAsync(() => inbox.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "INBOX UNAVAILABLE"),
                "No explanation for an unavailable inbox.");
            Click(inbox.Cancel);
            await opening;
            Assert.Equal("My draft", window.CurrentChat.Draft);
            window.CurrentChat.Draft = "";
            Assert.Empty(window.Host.Store.List());
        });
}
