using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Runtime;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task DesktopModelOptionsConfirmExactPromptScopeAndResetWithoutErasingDraft()
    {
        var requests = new List<ProviderOptions>();
        await WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.SavedText = "Existing notes";
            chat.Draft = "/model gpt-5.4 --reasoning high --session";
            var selecting = window.SendAsync();
            var review = await ModalAsync(window);
            Assert.Equal("Review model and charges · Hermes", review.Title);
            var contents = Assert.Single(review.Form.Children.OfType<TextBox>());
            Assert.True(contents.IsReadOnly);
            Assert.Contains("https://api.openai.com/v1/chat/completions", contents.Text);
            Assert.Contains("gpt-5.4", contents.Text);
            Assert.Contains("reasoning_effort = high", contents.Text);
            Assert.DoesNotContain("fixture-speed-key", contents.Text);
            Assert.Empty(requests);
            Assert.Null(chat.Id);
            Assert.Null(chat.Reasoning);
            Frame(review, "model-review");
            Click(review.Accept);
            await selecting;
            Assert.Equal("Existing notes", chat.Draft);
            Assert.Equal("gpt-5.4", chat.Model);
            Assert.Equal("gpt-6-astra", window.Host.Settings.Model);
            Assert.Equal("high", chat.Reasoning?.Effort);
            Assert.True(window.Chat.ResetReasoningButton.IsEffectivelyVisible);
            chat.Draft = "Summarize the plan";
            await window.SendAsync();
            Assert.Null(chat.Warning);
            Assert.NotNull(chat.Id);
            Assert.Equal(chat.Id, chat.Reasoning?.SessionId);
            var actual = Assert.Single(requests, r => r.ReasoningEffort != null);
            Assert.Equal("high", actual.ReasoningEffort);
            Assert.Null(actual.FastWindow);
            Assert.False(actual.AllowRequestRetries);
            Frame(window, "model-active");
            chat.Draft = "My draft";
            Click(window.Chat.ResetReasoningButton);
            Assert.Null(chat.Reasoning);
            Assert.Equal("My draft", chat.Draft);
            await window.SendAsync();
            Assert.Null(requests.Last().ReasoningEffort);
            Assert.Equal("gpt-5.4", requests.Last().Model);
            chat.Draft = "/model reset";
            var resetting = window.SendAsync();
            var reset = await ModalAsync(window);
            Click(reset.Accept);
            await resetting;
            Assert.Equal("gpt-6-astra", chat.Model);
            Assert.Equal("gpt-6-astra", window.Host.Store.Get(chat.Id!)!.Model);
            Assert.Equal(2, window.Host.Store.Messages(chat.Id!).Count(r => r.Role == "user"));
        }, SpeedSetup, observed: requests.Add);
    }

    [AvaloniaTheory]
    [InlineData("decline")]
    [InlineData("edited")]
    [InlineData("credentials")]
    [InlineData("pause")]
    [InlineData("another-client")]
    [InlineData("queue")]
    public Task DesktopModelOptionsCatchChangesDuringConsent(string action) => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var id = host.CreateInteractiveChat().Id;
        await window.OpenAsync(id);
        var chat = window.CurrentChat;
        var original = chat.Model;
        chat.Draft = "/reasoning medium --session";
        var selecting = window.SendAsync();
        var review = await ModalAsync(window);
        using var other = new AgentHost(host.Profile);
        switch (action)
        {
            case "edited": chat.Draft = "Current draft"; break;
            case "credentials": host.ConfigureTemporary(host.Settings, "changed-key"); break;
            case "pause": host.Pause.Engage(); break;
            case "another-client": other.ChooseChatModel(other.ReviewProvider(id), "different"); break;
            case "queue": other.Store.EnqueueInput(id, "held", []); break;
        }
        Click(action == "decline" ? review.Cancel : review.Accept);
        await selecting;
        Assert.Null(chat.Reasoning);
        Assert.Equal(action == "edited" ? "Current draft" : "/reasoning medium --session", chat.Draft);
        Assert.Equal(action == "another-client" ? "different" : original, host.Store.Get(id)!.Model);
        if (action == "queue") Assert.Equal("held", Assert.Single(host.Store.QueuedInputs(id)).Text);
        if (action != "decline") Assert.True(chat.HasWarning);
        Assert.Empty(host.Store.Messages(id));
    }, SpeedSetup);

    [AvaloniaFact]
    public Task DesktopModelOptionsPickerHasNoGlobalOrEndpointControls() => WithWindowAsync(async (window, _) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "/model";
        var selecting = window.SendAsync();
        var picker = await ModalAsync(window);
        Assert.Equal("Model for this conversation · Hermes", picker.Title);
        Assert.Empty(picker.Form.GetVisualDescendants().OfType<CheckBox>());
        var model = Assert.Single(picker.Form.GetVisualDescendants().OfType<TextBox>(), t => t.IsEffectivelyVisible && t.Text == "gpt-6-astra");
        Assert.Equal("gpt-6-astra", model.Text);
        model.Text = "gpt-5.4";
        var reasoning = Assert.Single(picker.Form.GetVisualDescendants().OfType<ComboBox>());
        reasoning.SelectedItem = "low";
        Frame(picker, "model-picker");
        Click(picker.Accept);
        var confirm = await ModalAsync(window);
        Assert.Equal("Review model and charges · Hermes", confirm.Title);
        Click(confirm.Accept);
        await selecting;
        Assert.Equal("gpt-5.4", chat.Model);
        Assert.Equal("low", chat.Reasoning?.Effort);
        Assert.Equal("gpt-6-astra", window.Host.Profile.Load().Model);
        Assert.Null(chat.Id);
        Assert.Empty(window.Host.Store.List());
    }, SpeedSetup);

    [AvaloniaTheory]
    [InlineData("/model other --global")]
    [InlineData("/model other --once")]
    [InlineData("/model other --provider private-value")]
    [InlineData("/model other --reasoning ultra")]
    [InlineData("/reasoning show")]
    [InlineData("/reasoning persistent")]
    [InlineData("/reasoning high\nother")]
    [InlineData("/q /reasoning low")]
    [InlineData("/q /model other")]
    public Task DesktopModelOptionsRejectUnsupportedAndNestedControls(string command) => WithWindowAsync(async (window, _) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = command;
        await window.SendAsync();
        Assert.True(chat.HasWarning);
        Assert.DoesNotContain("private-value", chat.Warning);
        Assert.Equal("gpt-6-astra", chat.Model);
        Assert.Equal(command, chat.Draft);
        Assert.Null(chat.Reasoning);
        Assert.Empty(window.Host.Store.List());
    }, SpeedSetup);

    [AvaloniaFact]
    public Task DesktopModelOptionsKeepActiveSpeedConsentSeparate() => WithWindowAsync(async (window, _) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "/fast fast";
        var selecting = window.SendAsync();
        Click((await ModalAsync(window)).Accept);
        await selecting;
        var speed = chat.Fast;
        Assert.NotNull(speed);
        chat.Draft = "/reasoning high";
        await window.SendAsync();
        Assert.Contains("/fast normal", chat.Warning);
        Assert.Same(speed, chat.Fast);
        chat.Draft = "/model gpt-5.4";
        var switching = window.SendAsync();
        Click((await ModalAsync(window)).Accept);
        await switching;
        Assert.Null(chat.Fast);
        Assert.Null(chat.Reasoning);
        Assert.Equal("gpt-5.4", chat.Model);
    }, SpeedSetup);
}
