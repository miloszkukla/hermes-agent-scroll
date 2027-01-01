using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.LocalModels;
using Hermes.LocalModels.Fixture;
using Hermes.LocalModels.Tests;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static async Task<string> InspectLocalModelAsync(MainWindow window, Sheet dialog, string scenario = "")
    {
        string root = window.Host.Profile.Root;
        string model = Path.Combine(root, "tiny-example.gguf");
        await File.WriteAllBytesAsync(model, GgufFixture.Model(), Token);
        if (scenario.Length > 0) await File.WriteAllTextAsync(model + ".scenario", scenario, Token);
        Assert.False(dialog.Accept.IsEnabled);
        SetupInput(dialog, "Absolute path to a GGUF file").Text = model;
        SetupInput(dialog, "Absolute path to llama-server").Text = FakeServer.Prepare(root);
        Click(ButtonNamed(dialog, "Inspect file"));
        await UntilAsync(() => dialog.Accept.IsEnabled || dialog.Error.IsVisible, "Inspection did not finish.");
        Assert.False(dialog.Error.IsVisible, dialog.Error.Text);
        Assert.True(dialog.Accept.IsEnabled);
        Assert.False(File.Exists(model + ".pid"));
        return model;
    }

    [AvaloniaFact]
    public Task LocalModelSetupCanInspectWithoutLaunchingAndRechecksTheSelection() =>
        WithWindowAsync(async (window, _) =>
        {
            if (!LocalServerSupport.IsSupported) return;
            window.CurrentChat.Draft = "keep my unfinished question";
            var opening = window.ChooseModelAsync();
            var setup = await ModalAsync(window);
            Click(ButtonNamed(setup, "Local server"));
            Click(ButtonNamed(setup, "Open a GGUF file…"));
            var dialog = await ModalAsync(window);
            string model = await InspectLocalModelAsync(window, dialog);
            Frame(dialog, "gguf-inspection");
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), l => l.Text?.Contains("RAM estimate") == true);
            var context = SetupInput(dialog, "Automatic");
            context.Text = "8192";
            await UntilAsync(() => !dialog.Accept.IsEnabled, "Outdated inspection still permitted a launch.");
            Click(ButtonNamed(dialog, "Inspect file"));
            await UntilAsync(() => dialog.Error.IsVisible, "The model limit was ignored.");
            Assert.Contains("context", dialog.Error.Text);
            Assert.False(dialog.Accept.IsEnabled);
            context.Text = "4096";
            Click(ButtonNamed(dialog, "Inspect file"));
            await UntilAsync(() => dialog.Accept.IsEnabled, "Reinspection did not finish.");
            Click(dialog.Accept);
            var approval = await ChildEditorAsync(dialog, "Run this local model?");
            Frame(approval, "gguf-approval");
            Assert.False(File.Exists(model + ".pid"));
            Click(approval.Cancel);
            await UntilAsync(() => dialog.Error.IsVisible, "Declining launch closed the inspection prematurely.");
            Assert.DoesNotContain("Starting", dialog.Error.Text);
            Click(dialog.Cancel);
            await opening.WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.Empty(window.Host.Store.List());
            Assert.Equal("keep my unfinished question", window.CurrentChat.Draft);
            Assert.False(File.Exists(model + ".pid"));
        }, host => host.Configure(host.Settings with { Model = "" }));

    [AvaloniaFact]
    public Task LocalModelChatSurvivesNavigationThenRequiresAProviderReviewAfterStopping() =>
        WithWindowAsync(async (window, provider) =>
        {
            if (!LocalServerSupport.IsSupported) return;
            var original = window.Host.Settings;
            window.CurrentChat.Draft = "/local";
            var opening = window.SendAsync();
            var dialog = await ModalAsync(window);
            string model = await InspectLocalModelAsync(window, dialog);
            Click(dialog.Accept);
            var approval = await ChildEditorAsync(dialog, "Run this local model?");
            Click(approval.Accept);
            await opening.WaitAsync(TimeSpan.FromSeconds(25), Token);
            var chat = window.CurrentChat;
            var local = Assert.IsType<LocalModelSession>(chat.LocalModel);
            Assert.Equal(local.SessionId, chat.Id);
            Assert.False(chat.NeedsProviderReview);
            Assert.False(window.ModelIndicator.IsVisible);
            Assert.False(window.Chat.ModelButton.IsEffectivelyVisible);
            Assert.False(window.Chat.PermissionsButton.IsEffectivelyVisible);
            Assert.Equal("Your local model is ready", window.Chat.Greeting.Text);
            await Assert.ThrowsAsync<InvalidOperationException>(() => window.ManageGoalAsync(chat));
            await Assert.ThrowsAsync<InvalidOperationException>(() => window.ManageLoopAsync(chat));
            Frame(window, "gguf-chat");
            chat.Draft = "Do not expand @file:missing";
            await window.SendAsync();
            Assert.Null(chat.Warning);
            Assert.Equal("Fixture ready", chat.Items.Last().Text);
            Assert.Empty(chat.Draft);
            await window.ObservePanesAsync();
            Assert.False(chat.NeedsProviderReview);
            chat.Draft = "keep this local";
            await window.FreshAsync();
            Assert.True(window.ModelIndicator.IsVisible);
            Assert.Empty(window.CurrentChat.Draft);
            Assert.Equal(original.Model, window.CurrentChat.Model);
            await Assert.ThrowsAsync<InvalidOperationException>(() => window.SwitchProfileAsync("different"));
            await Assert.ThrowsAsync<InvalidOperationException>(window.GatewayAsync);
            Click(window.ModelIndicator);
            await UntilAsync(() => window.CurrentChat.LocalModel == local, "The running model was lost on navigation.");
            Assert.Equal("keep this local", window.CurrentChat.Draft);
            var stop = window.StopModelAsync(local);
            var confirm = await ModalAsync(window);
            Click(confirm.Accept);
            await stop.WaitAsync(TimeSpan.FromSeconds(12), Token);
            Assert.False(local.IsRunning);
            Assert.Null(window.CurrentChat.LocalModel);
            Assert.True(window.CurrentChat.NeedsProviderReview);
            Assert.Equal(original.Model, window.Host.Settings.Model);
            Assert.Equal(original.BaseUrl, window.Host.Settings.BaseUrl);
            Assert.Equal("keep this local", window.CurrentChat.Draft);
            var retry = window.SendAsync();
            var review = await ModalAsync(window);
            Assert.Equal("Review provider · Hermes", review.Title);
            Click(review.Cancel);
            await retry.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Equal("keep this local", window.CurrentChat.Draft);
            Assert.Single(File.ReadLines(model + ".trace"), line => line == "chat");
            Assert.False(provider.Streaming.Task.IsCompleted);
            Assert.Equal(3, window.Host.Store.Messages(local.SessionId).Count);
        });

    [AvaloniaFact]
    public Task LocalModelStopsOnUnexpectedExitWhileAnotherChatIsVisible() =>
        WithWindowAsync(async (window, _) =>
        {
            if (!LocalServerSupport.IsSupported) return;
            var opening = window.ManageLocalModelAsync();
            var dialog = await ModalAsync(window);
            string model = await InspectLocalModelAsync(window, dialog, "exit-on-signal");
            Click(dialog.Accept);
            Click((await ChildEditorAsync(dialog, "Run this local model?")).Accept);
            await opening.WaitAsync(TimeSpan.FromSeconds(25), Token);
            var local = Assert.IsType<LocalModelSession>(window.CurrentChat.LocalModel);
            await window.FreshAsync();
            window.CurrentChat.Draft = "unrelated draft";
            await File.WriteAllTextAsync(model + ".stop", "", Token);
            await UntilAsync(() => !window.ModelIndicator.IsVisible, "The exited process stayed attached.");
            Assert.Equal("unrelated draft", window.CurrentChat.Draft);
            Assert.False(local.IsRunning);
            await window.OpenAsync(local.SessionId);
            Assert.True(window.CurrentChat.NeedsProviderReview);
            Assert.Null(window.CurrentChat.LocalModel);
        });

    [AvaloniaFact]
    public Task LocalModelCancelDuringStartupLeavesNoSession() =>
        WithWindowAsync(async (window, _) =>
        {
            if (!LocalServerSupport.IsSupported) return;
            var opening = window.ManageLocalModelAsync();
            var dialog = await ModalAsync(window);
            string model = await InspectLocalModelAsync(window, dialog, "block");
            Click(dialog.Accept);
            Click((await ChildEditorAsync(dialog, "Run this local model?")).Accept);
            await UntilAsync(() => File.Exists(model + ".trace"), "No startup probe.");
            Click(dialog.Cancel);
            await opening.WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.Empty(window.Host.Store.List());
            Assert.False(window.ModelIndicator.IsVisible);
            Assert.False(Directory.Exists("/proc/" + await File.ReadAllTextAsync(model + ".pid", Token)));
        });
}
