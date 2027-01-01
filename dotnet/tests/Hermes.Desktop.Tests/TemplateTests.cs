using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.Fixtures;
using Hermes.Routines;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData("/q /suggest accept 1")]
    [InlineData("/q edit 1 /blueprint meal-plan")]
    [InlineData("/s /bp hydration-move")]
    [InlineData("/q /suggestions catalog")]
    public Task DesktopTemplatesNeverForwardOperatorActions(string command) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = command;
            await window.SendAsync();
            Assert.Contains("Nothing was queued or sent", chat.Warning);
            Assert.Equal(command, chat.Draft);
            Assert.Empty(chat.Items);
            Assert.Empty(chat.LocalQueue);
            Assert.Empty(window.Host.Routines.List());
            Assert.Empty(window.Host.Routines.Suggestions());
        });

    [AvaloniaFact]
    public Task DesktopTemplatesListSearchFillAndReviewWithoutConsumingAttachments() =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Files.Add(DraftImage);
            chat.Draft = "/blueprint";
            var send = window.SendAsync();
            var list = await ModalAsync(window);
            Assert.Equal("Routine templates · Hermes", list.Title);
            Assert.False(ButtonNamed(list, "Unavailable").IsEnabled);
            Frame(list, "blueprint-catalog");
            var filter = Assert.Single(list.Form.Children.OfType<TextBox>());
            filter.Text = "custom-reminder";
            await UntilAsync(() => list.Form.GetVisualDescendants().OfType<Button>().Count(b => b.Content as string == "Set up") == 1,
                "The template filter did not reduce the list.");
            Click(ButtonNamed(list, "Set up"));
            var form = await ModalAsync(window);
            Assert.Equal("Custom reminder · Hermes", form.Title);
            var inputs = form.Form.GetVisualDescendants().OfType<TextBox>().Where(f => f.PlaceholderText != null).ToArray();
            Assert.Equal("local", inputs[^1].Text);
            var what = Assert.Single(inputs, f => f.PlaceholderText == "Remind me to…");
            what.Text = "Take a walk by the river";
            var time = Assert.Single(inputs, f => f.PlaceholderText == "What time?");
            time.Text = "24:00";
            Click(form.Accept);
            Assert.True(form.IsVisible);
            Assert.Contains("time", form.Error.Text, StringComparison.OrdinalIgnoreCase);
            time.Text = "16:30";
            var repeat = Assert.Single(form.Form.GetVisualDescendants().OfType<ComboBox>());
            repeat.SelectedItem = "weekdays";
            Frame(form, "blueprint-form");
            Click(form.Accept);
            var review = await ModalAsync(window);
            Assert.Equal("Review routine · Hermes", review.Title);
            var details = Assert.Single(review.Form.Children.OfType<TextBox>());
            Assert.True(details.IsReadOnly);
            Assert.Contains("30 16 * * 1-5", details.Text);
            Assert.Contains("Local routine inbox only", details.Text);
            Assert.Contains("Remind the user: Take a walk by the river", details.Text);
            Assert.Empty(window.Host.Routines.List());
            Frame(review, "blueprint-review");
            Click(review.Accept);
            await send;
            var job = Assert.Single(window.Host.Routines.List());
            Assert.Equal("Remind the user: Take a walk by the river", job.Prompt);
            Assert.Contains(job.Id, chat.Warning);
            Assert.True(chat.IsNotice);
            chat.Warning = "Test error";
            Assert.False(chat.IsNotice);
            Assert.Same(DraftImage, Assert.Single(chat.Files));
            Assert.Empty(chat.Items);
            Assert.Empty(chat.Draft);
            Assert.Empty(window.Host.Store.List());
        });

    [AvaloniaTheory]
    [InlineData("/bp morning-brief", "calendar")]
    [InlineData("/blueprint unknownzzzzzz", "matching")]
    [InlineData("/suggestions accept 1", "displayed")]
    [InlineData("/bp custom-reminder what=test\n/approve", "single line")]
    [InlineData("/suggest clear yes", "Use /suggestions")]
    public Task DesktopTemplatesRefuseUnavailableOrUnreviewedCommands(string command, string reason) =>
        WithWindowAsync(async (window, _) =>
        {
            window.CurrentChat.Draft = command;
            await window.SendAsync();
            Assert.Contains(reason, window.CurrentChat.Warning, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(command, window.CurrentChat.Draft);
            Assert.Empty(window.Host.Routines.List());
            Assert.Empty(window.Host.Store.List());
        });

    [AvaloniaTheory]
    [InlineData("decline")]
    [InlineData("recipient")]
    [InlineData("provider")]
    [InlineData("pause")]
    [InlineData("draft")]
    public Task DesktopTemplatesRecheckExternalConsentBeforeScheduling(string change)
    {
        var channels = new Channels();
        return WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            string draft = "/bp custom-reminder what=\" Review the schedule \" deliver=briefing";
            chat.Draft = draft;
            var send = window.SendAsync();
            Click((await ModalAsync(window)).Accept);
            var review = await ModalAsync(window);
            Assert.Equal("Schedule delivery", review.Accept.Content);
            Assert.Contains("briefing via matrix at team", Assert.Single(review.Form.Children.OfType<TextBox>()).Text);
            switch (change)
            {
                case "recipient": channels.Recipient = new("briefing", new string('b', 64)); break;
                case "provider": window.Host.ConfigureTemporary(window.Host.Settings, "changed-credential"); break;
                case "pause": window.Host.Pause.Engage(); break;
                case "draft": chat.Draft = "A later unsent thought"; break;
            }
            Click(change == "decline" ? review.Cancel : review.Accept);
            await send;
            if (change is not ("draft" or "decline")) Assert.True(chat.HasWarning);
            Assert.Equal(change == "draft" ? "A later unsent thought" : draft, chat.Draft);
            Assert.Empty(channels.Sent);
            Assert.Empty(window.Host.Routines.List());
            Assert.Empty(window.Host.Store.List());
        }, reports: channels);
    }

    [AvaloniaFact]
    public Task DesktopSuggestionsCatalogDefersCreationUntilTheOperatorConfirmsAgain() =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            var scheduler = window.Host.Routines;
            chat.Draft = "/suggest";
            var send = window.SendAsync();
            var list = await ModalAsync(window);
            Assert.Equal("Automation suggestions · Hermes", list.Title);
            Click(ButtonNamed(list, "Starter catalog"));
            var starters = await ModalAsync(window);
            Assert.Contains("Weekly review", Assert.Single(starters.Form.Children.OfType<TextBox>()).Text);
            Assert.Empty(scheduler.Suggestions());
            Click(starters.Accept);
            list = await ModalAsync(window);
            Assert.Equal(4, scheduler.Suggestions().Count);
            Assert.False(ButtonNamed(list, "Review", 1).IsEnabled);
            Assert.Empty(scheduler.List());
            Frame(list, "automation-suggestions");
            Click(ButtonNamed(list, "Review"));
            var review = await ModalAsync(window);
            Assert.Contains("Use only the fallback", Assert.Single(review.Form.Children.OfType<TextBox>()).Text);
            Assert.Empty(scheduler.List());
            Click(review.Accept);
            list = await ModalAsync(window);
            var job = Assert.Single(scheduler.List());
            Assert.Equal("Daily briefing", job.Name);
            Assert.Equal(3, scheduler.Suggestions().Count);
            Click(ButtonNamed(list, "Clear accepted records"));
            var clear = await ModalAsync(window);
            Assert.Contains(Assert.Single(scheduler.AcceptedSuggestionIds()), Assert.Single(clear.Form.Children.OfType<TextBox>()).Text);
            Click(clear.Accept);
            list = await ModalAsync(window);
            Assert.Empty(scheduler.AcceptedSuggestionIds());
            Assert.Equal(job.Id, Assert.Single(scheduler.List()).Id);
            Click(ButtonNamed(list, "Dismiss"));
            var dismiss = await ModalAsync(window);
            Assert.Contains("Important-mail monitor", Assert.Single(dismiss.Form.Children.OfType<TextBox>()).Text);
            Click(dismiss.Accept);
            Click((await ModalAsync(window)).Cancel);
            await send;
            Assert.Equal(2, scheduler.Suggestions().Count);
            Assert.Empty(chat.Items);
            Assert.Empty(chat.Draft);
        });

    [AvaloniaFact]
    public Task DesktopSuggestionsNumberDoesNotRetargetAnEntryAfterAnotherClientDecides() =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            var shown = window.Host.AddStarterSuggestions();
            chat.Draft = "/suggestions";
            var listing = window.SendAsync();
            Click((await ModalAsync(window)).Cancel);
            await listing;
            using var other = new AgentHost(window.Host.Profile);
            Assert.True(other.Routines.DismissSuggestion(other.ResolveSuggestion(shown[0].Id, null)));
            chat.Draft = "/suggestions dismiss 1";
            await window.SendAsync();
            Assert.Contains("unavailable", chat.Warning);
            chat.Draft = "/suggest dismiss 2";
            var decision = window.SendAsync();
            var confirmation = await ModalAsync(window);
            Assert.Contains(shown[1].Title, Assert.Single(confirmation.Form.Children.OfType<TextBox>()).Text);
            Click(confirmation.Accept);
            await decision;
            Assert.Equal(shown.Skip(2).Select(s => s.Id), window.Host.Routines.Suggestions().Select(s => s.Id));
            Assert.Empty(window.Host.Routines.List());
        });

    [AvaloniaFact]
    public Task DesktopSuggestionsFromChatNeedsTwoReviewsBeforeASinglePrivateProposal() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            var host = window.Host;
            chat.Workspace = Directory.CreateDirectory(Path.Combine(host.Profile.Root, "project")).FullName;
            File.WriteAllText(Path.Join(chat.Workspace, "status.md"), "do not include project text in evaluation");
            provider.NextAction = new("read", "read_file", """{"path":"status.md"}""");
            chat.Draft = "Summarize status.md";
            await window.SendAsync();
            provider.RepeatProposal = """{"name":"Project digest","schedule":"every weekday at 8am","prompt":"Summarize status.md"}""";
            int before = chat.Items.Count;
            Assert.Empty(host.Routines.Suggestions());
            chat.Draft = "/suggest from-chat";
            var proposal = window.SendAsync();
            var evaluation = await ModalAsync(window);
            Assert.Equal("Evaluate once", evaluation.Accept.Content);
            string? evidence = Assert.Single(evaluation.Form.Children.OfType<TextBox>()).Text;
            Assert.Contains("Summarize status.md", evidence);
            Assert.DoesNotContain("do not include project text", evidence);
            Click(evaluation.Accept);
            var save = await ModalAsync(window);
            Assert.Equal("Save suggestion", save.Accept.Content);
            Assert.Contains("Project digest", Assert.Single(save.Form.Children.OfType<TextBox>()).Text);
            Assert.Empty(host.Routines.Suggestions());
            Click(save.Accept);
            await proposal;
            Assert.Contains("Saved suggestion", chat.Warning);
            var suggestion = Assert.Single(host.Routines.Suggestions());
            Assert.Equal("usage", suggestion.Source);
            Assert.Equal(chat.Workspace, suggestion.Draft.Workspace);
            Assert.Equal(before, chat.Items.Count);
            Assert.Empty(host.Routines.List());
        });
}
