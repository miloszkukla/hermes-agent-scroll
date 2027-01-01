using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static MixturePreset ExampleMixture => new(
        new(ProviderKind.ChatCompletions, "https://research.invalid/v1", "research"),
        new(ProviderKind.ChatCompletions, "https://editor.invalid/v1", "editor"),
        new(ProviderKind.ChatCompletions, "https://combine.invalid/v1", "combine"));

    private static void ConfigureMixture(AgentHost host) =>
        host.Mixtures.Apply(host.Mixtures.Review(ExampleMixture));

    private static string ReviewedMixture(Sheet sheet)
    {
        var box = Assert.Single(sheet.Form.Children.OfType<TextBox>());
        Assert.True(box.IsReadOnly);
        return box.Text!;
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DesktopMixturePresetNeedsOneReviewAndNeverQueriesModels(bool third) => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var chat = window.CurrentChat;
        chat.Draft = "/moa setup";
        var setup = window.SendAsync();
        var sheet = await ModalAsync(window);
        Assert.Equal("Review preset", sheet.Accept.Content);
        var tabs = Assert.Single(sheet.Form.Children.OfType<TabControl>());
        Assert.Single(sheet.Form.Children.OfType<CheckBox>()).IsChecked = third;
        Assert.Equal(third, ((TabItem)tabs.Items[2]!).IsVisible);
        foreach (var (index, role, model) in new[]
        {
            (0, "Advisor 1", "research"), (1, "Advisor 2", "editor"), (2, "Advisor 3", "critic"), (3, "Aggregator", "combine")
        })
        {
            if (!third && index == 2) continue;
            tabs.SelectedIndex = index;
            sheet.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            SetupInput(sheet, role + " base URL").Text = $"https://{model}.invalid/v1";
            SetupInput(sheet, role + " model ID").Text = model;
        }
        if (third) Frame(sheet, "mixture-models");
        Click(sheet.Accept);
        var review = await ModalAsync(window);
        Assert.Equal("Save preset", review.Accept.Content);
        var content = ReviewedMixture(review);
        Assert.Contains("research.invalid", content);
        Assert.Equal(third, content.Contains("critic.invalid", StringComparison.Ordinal));
        Assert.Null(host.Mixtures.Read());
        Click(review.Accept);
        await setup;
        Assert.True(chat.IsNotice, chat.Warning);
        Assert.Contains("preset saved", chat.Warning);
        Assert.Empty(chat.Draft);
        var preset = Assert.IsType<MixturePreset>(host.Mixtures.Read());
        Assert.Equal(ExampleMixture, preset with { Third = null });
        Assert.Equal(third, preset.Third != null);
        chat.Draft = "/moa";
        var browsing = window.SendAsync();
        var status = await ModalAsync(window);
        if (third) Frame(status, "mixture-status");
        Click(status.Cancel);
        await browsing;
        chat.Draft = "/moa clear";
        var clearing = window.SendAsync();
        Click((await ModalAsync(window)).Cancel);
        await clearing;
        Assert.Equal(preset, host.Mixtures.Read());
        Assert.Equal("/moa clear", chat.Draft);
        clearing = window.SendAsync();
        Click((await ModalAsync(window)).Accept);
        await clearing;
        Assert.Null(host.Mixtures.Read());
        Assert.Empty(host.Store.List());
        Assert.Equal(0, host.Store.Usage().Requests);
    });

    [AvaloniaTheory]
    [InlineData("decline-first")]
    [InlineData("decline-second")]
    [InlineData("change-first")]
    [InlineData("change-second")]
    [InlineData("complete")]
    public Task DesktopMixtureRequiresBothReviewsForOneCombinedReply(string outcome) => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var chat = window.CurrentChat;
        const string question = "What should we verify before a release?";
        const string original = "/moa " + question;
        chat.Draft = original;
        var sending = window.SendAsync();
        var first = await ModalAsync(window);
        Assert.Equal("Ask advisors", first.Accept.Content);
        Assert.Contains(question, ReviewedMixture(first));
        Assert.Contains("https://research.invalid/v1/chat/completions", ReviewedMixture(first));
        Assert.Empty(host.Store.List());
        if (outcome == "complete") Frame(first, "mixture-advisors");
        if (outcome == "change-first") chat.Draft = "Something else";
        Click(outcome == "decline-first" ? first.Cancel : first.Accept);
        bool changed = outcome.StartsWith("change", StringComparison.Ordinal);
        if (outcome.EndsWith("first", StringComparison.Ordinal))
        {
            await sending;
            Assert.Empty(host.Store.List());
            Assert.Equal(changed ? "Something else" : original, chat.Draft);
            Assert.False(chat.Busy);
            return;
        }

        var second = await ModalAsync(window);
        Assert.Equal("Ask aggregator", second.Accept.Content);
        var transmission = ReviewedMixture(second);
        var replies = Assert.Single(second.Form.Children.OfType<TabControl>()).Items.OfType<TabItem>().ToArray();
        Assert.Equal(2, replies.Length);
        Assert.All(replies, reply =>
        {
            var box = Assert.IsType<TextBox>(reply.Content);
            Assert.True(box.IsReadOnly);
            Assert.Equal(FixtureProvider.Reply, box.Text);
        });
        Assert.Contains("https://combine.invalid/v1/chat/completions", transmission);
        Assert.Contains("Next steps", transmission);
        Assert.Contains(question, transmission);
        var row = Assert.Single(host.Store.List());
        Assert.Empty(host.Store.Messages(row.Id));
        Assert.Equal(2, host.Store.Usage().Requests);
        if (outcome == "complete") Frame(second, "mixture-aggregator");
        if (outcome == "change-second") chat.Draft = "Something else";
        Click(outcome == "decline-second" ? second.Cancel : second.Accept);
        await sending;
        Assert.False(chat.Busy);
        Assert.False(chat.Submitting);
        Assert.Equal(row.Id, chat.Id);
        Assert.Equal("local-model", chat.Model);
        Assert.Equal("local-model", host.Settings.Model);
        Assert.Equal("local-model", host.Store.Get(row.Id)!.Model);
        var receipt = Assert.Single(host.Store.Mixtures(row.Id));
        if (outcome != "complete")
        {
            Assert.Equal(MixtureStatus.Declined, receipt.Status);
            Assert.Empty(host.Store.Messages(row.Id));
            Assert.Equal(2, receipt.Requests.Count);
            Assert.Equal(changed ? "Something else" : original, chat.Draft);
            return;
        }

        Assert.True(chat.IsNotice, chat.Warning);
        Assert.Contains("answer saved", chat.Warning);
        Assert.Equal(MixtureStatus.Completed, receipt.Status);
        Assert.Equal(3, receipt.Requests.Count);
        Assert.Empty(chat.Draft);
        Assert.Equal(72, chat.InputTokens);
        Assert.Equal(48, chat.OutputTokens);
        Assert.Equal([question, FixtureProvider.Reply], host.Store.Messages(row.Id).Select(x => x.Content));
        Assert.True(host.Store.SelectPrompt(row.Id, -1, Token).IsMixture);
        var usage = window.UsageAsync();
        var report = await ModalAsync(window);
        await UntilAsync(() => report.GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Text == "Mixture requests by destination"), "Missing mixture costs.");
        Click(report.Cancel);
        await usage;
        chat.Draft = "/retry";
        await window.SendAsync();
        Assert.NotEqual(row.Id, window.CurrentChat.Id);
        Assert.Equal("/moa -- " + question, window.CurrentChat.Draft);
        Assert.Equal(3, host.Store.Usage().Requests);
    }, ConfigureMixture);

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DesktopMixtureProtectsUnrelatedSavedTextAndNeverIncludesItInEitherRequest(bool existing) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            const string privateText = "unrelated draft";
            if (existing)
            {
                var previous = host.Sessions.New("Release", null, host.Settings.Model, privateText);
                host.Store.Append(previous.Id, new("user", "private original"));
                host.Store.Append(previous.Id, new("assistant", "private answer"));
                await window.OpenAsync(previous.Id);
            }
            var chat = window.CurrentChat;
            Assert.Equal(privateText, chat.Draft);
            chat.Draft = "/moa -- /status";
            var run = window.SendAsync();
            for (int step = 0; step < 2; step++)
            {
                var review = await ModalAsync(window);
                string text = ReviewedMixture(review);
                Assert.DoesNotContain(privateText, text);
                Assert.DoesNotContain("private original", text);
                Assert.DoesNotContain("private answer", text);
                Assert.Contains("/status", text);
                Click(review.Accept);
            }
            await run;
            Assert.True(chat.IsNotice, chat.Warning);
            Assert.Equal(privateText, chat.Draft);
            Assert.Equal(privateText, host.Store.Get(chat.Id!)!.Draft);
            Assert.Equal("/status", host.Store.LatestUserMessage(chat.Id!)!.Content);
            Assert.Equal(existing ? privateText : "", host.Profile.ReadDraft());
        }, host =>
        {
            ConfigureMixture(host);
            FreshDraft.Save(host.Profile, "unrelated draft", null, "");
        });

    [AvaloniaFact]
    public Task DesktopMixtureStopPreservesTheDraftAndNeverOffersTheSecondReview() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        const string question = "/moa Pause both advisors";
        chat.Draft = question;
        var run = window.SendAsync();
        Click((await ModalAsync(window)).Accept);
        await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.True(chat.Busy);
        await window.StopAsync();
        await run;
        Assert.False(chat.Busy);
        Assert.Equal(question, chat.Draft);
        Assert.DoesNotContain(window.OwnedWindows.OfType<Sheet>(), w => w.IsVisible);
        var id = Assert.IsType<string>(chat.Id);
        Assert.Empty(window.Host.Store.Messages(id));
        var receipt = Assert.Single(window.Host.Store.Mixtures(id));
        Assert.Equal(MixtureStatus.Cancelled, receipt.Status);
        Assert.NotEmpty(receipt.Requests);
        Assert.DoesNotContain(receipt.Requests, r => r.Aggregator);
    }, ConfigureMixture);

    [AvaloniaTheory]
    [InlineData("attachment")]
    [InlineData("conflict")]
    [InlineData("option")]
    [InlineData("context")]
    public Task DesktopMixtureRejectsUnsupportedInputWithoutSending(string kind) => WithWindowAsync(async (window, _) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = kind switch
        {
            "option" => "/moa --discard",
            "context" => "/moa summarize @file:notes.md",
            _ => "/moa explain"
        };
        var original = chat.Draft;
        if (kind == "attachment") chat.Files.Add(DraftImage);
        if (kind == "conflict") chat.DraftConflict = true;
        await window.SendAsync();
        Assert.True(chat.HasWarning);
        Assert.Equal(original, chat.Draft);
        Assert.Empty(window.Host.Store.List());
        Assert.Equal(0, window.Host.Store.Usage().Requests);
        if (kind == "attachment") Assert.Same(DraftImage, Assert.Single(chat.Files));
        chat.DraftConflict = false;
    }, ConfigureMixture);
}
