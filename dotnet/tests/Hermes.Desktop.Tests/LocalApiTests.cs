using System.Net;
using System.Net.Http.Headers;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Desktop.Views;
using Hermes.Server;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static async Task ClickApiAsync(Sheet sheet, string label)
    {
        await UntilAsync(() =>
        {
            sheet.UpdateLayout();
            return sheet.GetVisualDescendants().OfType<Button>().Any(b =>
                b.Content as string == label && b.IsEffectivelyVisible && b.IsEffectivelyEnabled);
        }, "No API action named " + label);
        Click(ButtonNamed(sheet, label));
    }

    private static TextBox ApiInput(Sheet sheet, string placeholder)
    {
        sheet.UpdateLayout();
        return sheet.GetVisualDescendants().OfType<TextBox>().Single(b => b.PlaceholderText == placeholder);
    }

    [AvaloniaFact]
    public Task LocalApiSharesOnlyTheOriginalChatAndKeepsLocalRepliesInPrivateBranches() =>
        WithWindowAsync(async (window, _) =>
        {
            using var registry = new Hermes.SessionServer.ApiSessionRegistry(window.Host);
            var shared = registry.Create("Shared conversation");
            Assert.True(shared.ApiManaged);
            var store = window.Host.Store;
            store.Append(shared.Id, new("user", "A shared note"));
            await window.OpenAsync(shared.Id);
            window.UpdateLayout();
            Assert.False(window.CurrentChat.CanPost);
            Assert.False(window.Chat.Composer.IsEffectivelyVisible);
            Assert.True(window.Chat.PrivateBranch.IsEffectivelyVisible);
            Assert.Throws<InvalidOperationException>(() => store.EnqueueInput(shared.Id, "Secret", []));
            await Assert.ThrowsAsync<InvalidOperationException>(() => window.Host.SendAsync(shared.Id, "Secret", cancellationToken: Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => window.AttachAsync());
            Assert.Empty(window.Host.ContextBreakdown(shared.Id, Token, canUseDesktop: true).Toolsets);
            Frame(window, "api-chat");
            Click(window.Chat.PrivateBranch);
            await UntilAsync(() => window.CurrentChat is { ApiManaged: false, Id: not null }, "No private branch opened.");
            var local = window.CurrentChat.Id!;
            Assert.NotEqual(shared.Id, local);
            Assert.True(window.CurrentChat.CanPost);
            Assert.False(registry.Owns(local));
            window.CurrentChat.Draft = "A private follow-up";
            var review = window.SendAsync();
            var dialog = await ModalAsync(window);
            Assert.Equal("Review provider · Hermes", dialog.Title);
            Click(dialog.Accept);
            await review;
            Assert.Single(store.Messages(local));
            Assert.Equal("A private follow-up", window.CurrentChat.Draft);
            await window.SendAsync();
            Assert.Contains(store.Messages(local), m => m.Content == "A shared note");
            Assert.Contains(store.Messages(local), m => m.Content == "A private follow-up");
            Assert.Equal("A shared note", Assert.Single(store.Messages(shared.Id)).Content);
            Assert.Equal(shared.Id, Assert.Single(registry.List()).Id);
            Assert.Null(registry.Get(local));
        });

    [AvaloniaFact]
    public Task LocalApiReviewsWebhookBeforeStartingAndUsesAnIsolatedLoopbackPort() =>
        WithWindowAsync(async (window, _) =>
        {
            string keyName = "TEST_BEARER_" + Environment.ProcessId;
            string secretName = "TEST_SIGNING_" + Environment.ProcessId;
            string bearer = Guid.NewGuid().ToString();
            string signing = Guid.NewGuid().ToString();
            Environment.SetEnvironmentVariable(keyName, bearer);
            Environment.SetEnvironmentVariable(secretName, signing);
            try
            {
                Assert.Null(window.Api);
                var managing = window.LocalApiAsync();
                var panel = await ModalAsync(window);
                var api = Assert.IsType<DesktopApi>(window.Api);
                Assert.False(api.IsRunning);
                await ClickApiAsync(panel, "Edit endpoint");
                var endpoint = await ChildEditorAsync(panel, "API endpoint");
                ApiInput(endpoint, "Bearer variable name").Text = keyName;
                endpoint.Form.GetVisualDescendants().OfType<NumericUpDown>().Single().Value = 0;
                Click(endpoint.Accept);
                await UntilAsync(() => api.Settings.KeyEnv == keyName, "Endpoint was not saved.");
                Assert.Equal(0, api.Settings.Port);
                await ClickApiAsync(panel, "Add route");
                var editor = await ChildEditorAsync(panel, "Add webhook");
                ApiInput(editor, "Route name").Text = "build";
                ApiInput(editor, "Signing variable name").Text = secretName;
                ApiInput(editor, "Event names").Text = "build.finished";
                ApiInput(editor, "Prompt template").Text = "Summarize build {build.id} for {repository.name}.";
                Frame(editor, "webhook-editor");
                await ClickApiAsync(editor, "Preview sample");
                var preview = await ChildEditorAsync(editor, "Webhook preview");
                Frame(preview, "webhook-preview");
                Assert.Contains(preview.Form.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text == "Summarize build 17 for demo.");
                ApiInput(preview, "Sample JSON").Text = """{"type":"irrelevant"}""";
                await ClickApiAsync(preview, "Render preview");
                Assert.Contains(preview.Form.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text == "This event would be ignored.");
                Assert.Empty(api.Settings.Routes);
                Assert.Empty(window.Host.Store.List());
                Click(preview.Cancel);
                Click(editor.Accept);
                await UntilAsync(() => api.Settings.Routes.Count == 1, "The new route was not saved.");
                Assert.False(api.Settings.Routes[0].Enabled);
                string settingsFile = Path.Combine(window.Host.Profile.Home, "desktop-api.json");
                var disk = File.ReadAllText(settingsFile);
                Assert.DoesNotContain("irrelevant", disk);
                Assert.DoesNotContain(bearer, disk);
                Assert.DoesNotContain(signing, disk);
                await ClickApiAsync(panel, "Enable");
                Assert.True(api.Settings.Routes[0].Enabled);
                Assert.False(api.IsRunning);
                await ClickApiAsync(panel, "Review start");
                var confirm = await ChildEditorAsync(panel, "Start the local API?");
                Assert.False(api.IsRunning);
                Click(confirm.Cancel);
                await ClickApiAsync(panel, "Review start");
                confirm = await ChildEditorAsync(panel, "Start the local API?");
                Click(confirm.Accept);
                await UntilAsync(() => api.Address != null && window.ApiIndicator.IsVisible, "No loopback address was assigned.");
                var address = api.Address!;
                Assert.Equal("127.0.0.1", address.Host);
                Assert.InRange(address.Port, 1, 65535);
                Frame(panel, "api-running");
                Click(panel.Cancel);
                await managing;
                Assert.True(api.IsRunning);
                await Assert.ThrowsAsync<InvalidOperationException>(() => window.SettingsAsync());
                await Assert.ThrowsAsync<InvalidOperationException>(() => window.SwitchProfileAsync("elsewhere"));
                await Assert.ThrowsAsync<InvalidOperationException>(() => window.GatewayAsync());
                using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = address };
                using var unauthorized = await client.GetAsync("v1/models", Token);
                Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                Assert.Contains("hermes-agent", await client.GetStringAsync("v1/models", Token));
                Assert.Empty(window.Host.Store.List());
                managing = window.LocalApiAsync();
                panel = await ModalAsync(window);
                await ClickApiAsync(panel, "Stop API");
                await UntilAsync(() => !api.IsRunning && !window.ApiIndicator.IsVisible, "The local API did not stop.");
                await ClickApiAsync(panel, "Disable");
                Assert.False(api.Settings.Routes[0].Enabled);
                await ClickApiAsync(panel, "Delete");
                var deleting = await ChildEditorAsync(panel, "Delete webhook?");
                Click(deleting.Accept);
                await UntilAsync(() => api.Settings.Routes.Count == 0, "Delete did not remove the route.");
                Click(panel.Cancel);
                await managing;
                await window.SwitchProfileAsync("elsewhere");
                Assert.Null(window.Api);
            }
            finally
            {
                Environment.SetEnvironmentVariable(keyName, null);
                Environment.SetEnvironmentVariable(secretName, null);
            }
        });

    [AvaloniaFact]
    public Task LocalApiOwnerStopsWithWindowAndIsOffOnNextLaunch() => WithWindowAsync(async (window, _) =>
    {
        string variable = "TEST_AUTOSTOP_" + Environment.ProcessId;
        Environment.SetEnvironmentVariable(variable, Guid.NewGuid().ToString());
        try
        {
            var managing = window.LocalApiAsync();
            var dialog = await ModalAsync(window);
            var controller = window.Api!;
            controller.Save(new(0, variable, []));
            await ClickApiAsync(dialog, "Reload settings");
            await ClickApiAsync(dialog, "Review start");
            Click((await ChildEditorAsync(dialog, "Start the local API?")).Accept);
            await UntilAsync(() => window.ApiIndicator.IsVisible, "The server did not start.");
            Click(dialog.Cancel);
            await managing;
            var profile = window.Host.Profile;
            window.Close();
            await UntilAsync(() => !window.IsVisible, "The window did not finish shutting down.");
            Assert.False(controller.IsRunning);
            Assert.True(controller.Completion.IsCompletedSuccessfully);
            using var next = new Application.AgentHost(profile);
            await using var stopped = new DesktopApi(next);
            Assert.Equal(variable, stopped.Settings.KeyEnv);
            Assert.False(stopped.IsRunning);
            Assert.Null(stopped.Address);
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    });
}
