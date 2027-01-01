using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hermes.Application;
using Hermes.Runtime;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static void SpeedSetup(AgentHost host) => host.Configure(host.Settings with
    {
        Model = "gpt-6-astra", Protocol = ProviderKind.ChatCompletions, KeyVariable = "",
        BaseUrl = "https://api.openai.com/v1"
    }, "fixture-speed-key");

    [AvaloniaTheory]
    [InlineData(BusyInputMode.Steer)]
    [InlineData(BusyInputMode.Queue)]
    [InlineData(BusyInputMode.Interrupt)]
    public async Task DesktopSpeedNeverAppliedToBusyInput(BusyInputMode mode)
    {
        var requests = new List<ProviderOptions>();
        await WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "/fast fast";
            var selecting = window.SendAsync();
            Click((await ModalAsync(window)).Accept);
            await selecting;
            chat.Draft = "Pause to review";
            provider.IgnoreCancellation = true;
            var send = window.SendAsync();
            try
            {
                await provider.Streaming.Task.WaitAsync(Token);
                await UntilAsync(() => chat.CanSteer, "The desktop did not observe the admitted turn.");
                BusyEnter(window, "Next question");
                await UntilAsync(() => !chat.Submitting, "Busy action did not finish.");
                Assert.Null(chat.FollowUp);
                if (mode == BusyInputMode.Queue)
                    Assert.Equal("Next question", Assert.Single(chat.LocalQueue).Text);
                else
                {
                    Assert.Empty(chat.LocalQueue);
                    Assert.Equal("Next question", chat.Draft);
                    Assert.Equal(mode == BusyInputMode.Interrupt, chat.Turn!.IsCancellationRequested);
                }
            }
            finally { provider.Finish.TrySetResult(); }
            await send;
            if (mode != BusyInputMode.Queue)
            {
                Assert.Equal("Next question", chat.Draft);
                BusyEnter(window);
                Assert.Equal("Next question", chat.Draft);
                Assert.Single(window.Host.Store.Messages(chat.Id!), r => r.Role == "user");
                await window.SendAsync();
            }
            Assert.Equal(["Pause to review", "Next question"], window.Host.Store.Messages(chat.Id!)
                .Where(r => r.Role == "user").Select(r => r.Content));
            Assert.Single(requests, r => r.FastWindow != null);
            Assert.Null(requests.Last().FastWindow);
        }, host =>
        {
            SpeedSetup(host);
            host.BusyInput.Select(mode);
        }, observed: requests.Add);
    }

    [AvaloniaTheory]
    [InlineData("/fast on", FastMode.Fast)]
    [InlineData("/FAST ultra", FastMode.Ultrafast)]
    [InlineData("/fast auto", FastMode.Auto)]
    [InlineData("/fast cold", FastMode.Cold)]
    public async Task DesktopSpeedConfirmBindsFirstDirectPromptAndShowsAnOffButton(string command, FastMode mode)
    {
        var requests = new List<ProviderOptions>();
        await WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = command;
            var selecting = window.SendAsync();
            var review = await ModalAsync(window);
            Assert.Equal("Review provider charges · Hermes", review.Title);
            var contents = Assert.Single(review.Form.Children.OfType<TextBox>());
            Assert.True(contents.IsReadOnly);
            Assert.Contains("https://api.openai.com/v1/chat/completions", contents.Text);
            Assert.Contains("gpt-6-astra", contents.Text);
            Assert.Contains("increase", contents.Text);
            Assert.DoesNotContain("fixture-speed-key", contents.Text);
            Assert.Empty(requests);
            Assert.Null(chat.Fast);
            Assert.Null(chat.Id);
            if (mode == FastMode.Auto) Frame(review, "speed-review");
            Click(review.Accept);
            await selecting;
            Assert.Equal("", chat.Draft);
            Assert.Equal(mode, chat.Fast!.Mode);
            Assert.Null(chat.Id);
            Assert.True(window.Chat.NormalSpeedButton.IsEffectivelyVisible);
            chat.Draft = "Summarize the plan";
            await window.SendAsync();
            Assert.Null(chat.Warning);
            Assert.NotNull(chat.Id);
            Assert.Equal(chat.Id, chat.Fast.SessionId);
            var route = Assert.Single(requests, r => r.FastWindow != null);
            Assert.Equal(mode, route.FastWindow!.Mode);
            Assert.False(route.AllowRequestRetries);
            if (mode == FastMode.Auto) Frame(window, "speed-active");
            chat.Draft = "/fast status";
            await window.SendAsync();
            Assert.Contains(FastCommand.Word(mode), chat.Warning);
            Assert.DoesNotContain("fixture-speed-key", chat.Warning);
            chat.Draft = "Keep this draft";
            Click(window.Chat.NormalSpeedButton);
            Assert.Null(chat.Fast);
            Assert.Equal("Keep this draft", chat.Draft);
            await window.SendAsync();
            Assert.Null(chat.Warning);
            Assert.Single(requests, r => r.FastWindow != null);
            Assert.Null(requests.Last().FastWindow);
        }, SpeedSetup, observed: requests.Add);
    }

    [AvaloniaTheory]
    [InlineData("decline")]
    [InlineData("changed")]
    [InlineData("edited")]
    [InlineData("pause")]
    [InlineData("picker")]
    public Task DesktopSpeedConsentNeverOutlivesTheReviewedState(string action) => WithWindowAsync(async (window, _) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = action == "picker" ? "/fast" : "/fast fast";
        chat.SavedText = "Private draft";
        var selecting = window.SendAsync();
        if (action == "picker")
        {
            var menu = await ModalAsync(window);
            Assert.Equal("Processing speed · Hermes", menu.Title);
            Click(ButtonNamed(menu, "Auto  ·  First minute of each direct turn"));
        }
        var review = await ModalAsync(window);
        if (action == "edited") chat.Draft = "User edits";
        if (action == "changed") window.Host.ConfigureTemporary(window.Host.Settings, "changed-key");
        if (action == "pause") window.Host.Pause.Engage("Later");
        Click(action == "decline" ? review.Cancel : review.Accept);
        await selecting;
        Assert.Empty(window.Host.Store.List());
        if (action == "picker")
        {
            Assert.Equal(FastMode.Auto, chat.Fast?.Mode);
            Assert.Equal("Private draft", chat.Draft);
            chat.Draft = "/fast normal";
            await window.SendAsync();
            Assert.Null(chat.Fast);
            Assert.Equal("Private draft", chat.Draft);
        }
        else
        {
            Assert.Null(chat.Fast);
            Assert.Equal(action == "edited" ? "User edits" : "/fast fast", chat.Draft);
            if (action != "decline") Assert.True(chat.HasWarning);
        }
        chat.Draft = "";
        chat.SavedText = null;
    }, SpeedSetup);

    [AvaloniaFact]
    public async Task DesktopSpeedQueuedFollowupStaysOrdinaryAndLiveSharingRequiresClearingFirst()
    {
        var requests = new List<ProviderOptions>();
        await WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "/fast fast";
            var selecting = window.SendAsync();
            Click((await ModalAsync(window)).Accept);
            await selecting;
            chat.Draft = "Pause to review";
            var send = window.SendAsync();
            await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await UntilAsync(() => chat.CanSteer, "The desktop did not observe the admitted turn.");
            Assert.False(window.Chat.NormalSpeedButton.IsEnabled);
            chat.Draft = "/fast off";
            await window.SendAsync();
            Assert.Equal(FastMode.Fast, chat.Fast?.Mode);
            chat.Draft = "Ordinary next question";
            await window.QueueLocalDraftAsync(chat);
            Assert.Equal("Ordinary next question", Assert.Single(window.Host.Store.QueuedInputs(chat.Id!)).Text);
            provider.Finish.TrySetResult();
            await send;
            Assert.Empty(chat.LocalQueue);
            Assert.Single(requests, p => p.FastWindow != null);
            Assert.Null(requests.Last().FastWindow);
            chat.Draft = "/live share";
            await window.SendAsync();
            Assert.Contains("/fast off", chat.Warning);
            Assert.False(chat.HasLiveStatus);
            Assert.Equal(2, window.Host.Store.Messages(chat.Id!).Count(m => m.Role == "user"));
            chat.Draft = "/fast off";
            await window.SendAsync();
            Assert.False(chat.HasFast);
        }, SpeedSetup, observed: requests.Add);
    }

    [AvaloniaTheory]
    [InlineData("/fast --global", "Global")]
    [InlineData("/fast wrong", "Global")]
    [InlineData("/fast fast", "unavailable")]
    [InlineData("/q /fast on", "idle private chat")]
    [InlineData("/queue edit 1 /fast", "idle private chat")]
    [InlineData("/s /fast", "idle private chat")]
    public Task DesktopSpeedRejectsControlReplayAndIneligibleProviders(string command, string reason) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = command;
            await window.SendAsync();
            Assert.Contains(reason, chat.Warning);
            Assert.False(chat.HasFast);
            Assert.Equal(command, chat.Draft);
            Assert.Empty(chat.LocalQueue);
            Assert.Empty(window.Host.Store.List());
            chat.Draft = "";
        });

    [AvaloniaFact]
    public Task DesktopSpeedNeverEditsAGatewayOrThePrivateProfile() =>
        WithGatewayWindowAsync(false, async (window, _, _, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "/fast auto";
            await window.SendAsync();
            Assert.Contains("idle private chat", chat.Warning);
            Assert.False(chat.HasFast);
            Assert.Null(chat.Id);
            Assert.Empty(window.Host.Store.List());
        });
}
