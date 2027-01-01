using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Desktop.Views;
using Hermes.Fixtures;
using Hermes.Portal;
using Hermes.Portal.Tests;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task SignInShowsUserCodeAndAppliesAnInMemorySession()
    {
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var portal = new NousPortal(new Handler(async (number, _, token) =>
        {
            if (number == 1) return Fixture.Device();
            await complete.Task.WaitAsync(token);
            return Fixture.Grant();
        }), Fixture.Models());
        return WithWindowAsync(async (window, _) =>
        {
            var editing = window.SettingsAsync();
            var settings = await ModalAsync(window);
            var fields = settings.GetVisualDescendants().OfType<TextBox>().ToList();
            fields.Single(f => f.PlaceholderText == "Provider base URL").Text = NousPortal.InferenceBaseUrl;
            fields.Single(f => f.PlaceholderText == "Optional environment variable").Text = "UNUSED_KEY";
            var start = settings.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == "Sign in to Nous Portal");
            await UntilAsync(() => start.IsEffectivelyVisible, "Nous sign-in did not appear.");
            Click(start);
            await UntilAsync(() => settings.OwnedWindows.OfType<Sheet>().Any(), "No verification dialog.");
            var verification = Assert.Single(settings.OwnedWindows.OfType<Sheet>());
            await UntilAsync(() => verification.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Any(t => t.Text == Fixture.PublicCode), "The short user code was missing.");
            var labels = verification.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
            Assert.Contains(Fixture.VerifyUrl, labels);
            Assert.DoesNotContain(labels, text => text?.Contains(Fixture.PrivateCode) == true);
            complete.SetResult();
            await UntilAsync(() => !verification.IsVisible && start.Content?.ToString() == "Use signed-in Nous account",
                "The approved sign-in did not finish.");
            Assert.True(portal.IsSignedIn);
            fields.Single(f => f.PlaceholderText == "Model ID").Text = "offline";
            Click(settings.Accept);
            Assert.True(await editing);
            var saved = window.Host.Profile.Load();
            Assert.Equal(NousPortal.InferenceBaseUrl, saved.BaseUrl);
            Assert.Empty(saved.KeyVariable);
            Assert.Equal("offline", Assert.Single(await window.Host.ModelsAsync(saved, token: Token)));
            Assert.DoesNotContain(Fixture.Access, File.ReadAllText(window.Host.Profile.SettingsPath));
        }, portal: portal);
    }

    [AvaloniaFact]
    public Task CancelVerificationCancelsPollingAndLeavesSettingsAlone()
    {
        var polling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var portal = new NousPortal(new Handler(async (number, _, token) =>
        {
            if (number == 1) return Fixture.Device();
            polling.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { stopped.TrySetResult(); }
            return Fixture.Grant();
        }), Fixture.Models());
        return WithWindowAsync(async (window, _) =>
        {
            var previous = window.Host.Settings;
            var editing = window.SettingsAsync();
            var settings = await ModalAsync(window);
            settings.GetVisualDescendants().OfType<TextBox>().Single(f => f.PlaceholderText == "Provider base URL").Text =
                NousPortal.InferenceBaseUrl;
            var start = settings.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == "Sign in to Nous Portal");
            await UntilAsync(() => start.IsEffectivelyVisible, "Nous sign-in did not appear.");
            Click(start);
            await polling.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Click(Assert.Single(settings.OwnedWindows.OfType<Sheet>()).Cancel);
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.False(portal.IsSignedIn);
            Click(settings.Cancel);
            Assert.False(await editing);
            Assert.Equal(previous, window.Host.Settings);
        }, portal: portal);
    }

    [AvaloniaFact]
    public Task SelectingSshDisablesDockerAndPersistsOnlyTheConfiguredAccount() => WithWindowAsync(async (window, _) =>
    {
        var editing = window.SettingsAsync();
        var sheet = await ModalAsync(window);
        Assert.Single(sheet.Form.Children.OfType<TabControl>()).SelectedIndex = 1;
        CheckBox Option(string name) => sheet.GetVisualDescendants().OfType<CheckBox>().Single(c => Equals(c.Content, name));
        await UntilAsync(() => sheet.GetVisualDescendants().OfType<CheckBox>().Any(c => Equals(c.Content, "Run terminal commands over SSH")),
            "Missing SSH settings.");
        var docker = Option("Run terminal commands in Docker");
        docker.IsChecked = true;
        Option("Run terminal commands over SSH").IsChecked = true;
        Assert.False(docker.IsChecked);
        TextBox Input(string name) => sheet.GetVisualDescendants().OfType<TextBox>().Single(f => f.PlaceholderText == name);
        Input("SSH host").Text = "demo.invalid";
        Input("Login name").Text = "user";
        Click(sheet.Accept);
        Assert.True(await editing.WaitAsync(TimeSpan.FromSeconds(10), Token));
        var settings = window.Host.Profile.Load();
        Assert.Null(settings.Docker);
        Assert.Equal("demo.invalid", settings.Ssh?.Host);
        Assert.Equal("user", settings.Ssh?.User);
        Assert.Null(settings.Ssh?.IdentityFile);
    });

    [AvaloniaFact]
    public Task DeliverySelectionRequiresReviewAndNeverSilentlyRebindsAnAlias()
    {
        var channels = new Channels();
        return WithWindowAsync(async (window, _) =>
        {
            var scheduler = window.Host.Routines;
            var routine = scheduler.Create(new("Morning", "Summarize", "every 2h", Paused: true));
            var editing = window.EditRoutineAsync(routine);
            var form = await ModalAsync(window);
            ComboBox Recipient(Sheet owner) => owner.GetVisualDescendants().OfType<ComboBox>()
                .Single(c => Equals(c.Items[0], "Local only"));
            Recipient(form).SelectedIndex = 1;
            Click(form.Accept);
            var confirm = Assert.Single(form.OwnedWindows.OfType<Sheet>());
            Assert.Contains(confirm.GetVisualDescendants().OfType<TextBlock>(), label => label.Text?.Contains("team") == true);
            Click(confirm.Cancel);
            await UntilAsync(() => form.Accept.IsEnabled, "The editor did not recover from cancellation.");
            Assert.Null(scheduler.Get(routine.Id)!.Draft.Delivery);
            Click(form.Accept);
            Click(Assert.Single(form.OwnedWindows.OfType<Sheet>()).Accept);
            await editing.WaitAsync(TimeSpan.FromSeconds(10), Token);
            var saved = scheduler.Get(routine.Id)!;
            Assert.Equal(channels.Recipient, saved.Draft.Delivery);

            channels.Recipient = new("briefing", new string('b', 64));
            var changed = window.EditRoutineAsync(saved);
            form = await ModalAsync(window);
            Assert.Equal(-1, Recipient(form).SelectedIndex);
            Click(form.Accept);
            await UntilAsync(() => form.Error.IsVisible, "A changed alias was not blocked.");
            Assert.Equal(saved.Draft.Delivery, scheduler.Get(routine.Id)!.Draft.Delivery);
            Recipient(form).SelectedIndex = 0;
            Click(form.Accept);
            await changed.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Null(scheduler.Get(routine.Id)!.Draft.Delivery);
        }, reports: channels);
    }
}
