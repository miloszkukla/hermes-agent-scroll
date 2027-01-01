using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Runtime;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task ChangedProviderNeedsAReviewAndASeparateSendForEveryExistingChat() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateChat("Private conversation").Id;
            var other = host.CreateChat("Keep local").Id;
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            chat.Draft = "Existing history";
            await window.SendAsync();
            var before = host.Store.Messages(id);
            host.Configure(host.Settings with
            {
                BaseUrl = "https://provider.example/v1", Protocol = ProviderKind.Responses, Model = "other-model"
            });
            chat.Draft = "Please continue";
            var review = window.SendAsync();
            var dialog = await ModalAsync(window);
            Frame(dialog, "provider-change");
            Assert.Equal("Review provider · Hermes", dialog.Title);
            Assert.Equal("Switch provider", dialog.Accept.Content);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), label =>
                label.Text?.Contains("https://provider.example/v1") == true);
            Click(dialog.Cancel);
            await review;
            Assert.True(host.ReviewProvider(id).NeedsConfirmation);
            Assert.Equal("Review provider", chat.ModelLabel);
            Assert.Equal("Please continue", chat.Draft);
            Assert.Equal(before.Count, host.Store.Messages(id).Count);
            review = window.SendAsync();
            Click((await ModalAsync(window)).Accept);
            await review;
            Assert.False(host.ReviewProvider(id).NeedsConfirmation);
            Assert.Equal("other-model", chat.Model);
            Assert.Equal("Please continue", chat.Draft);
            Assert.Equal(before.Count, host.Store.Messages(id).Count);
            await window.SendAsync();
            Assert.Equal("", chat.Draft);
            Assert.Equal(2, host.Store.Messages(id).Count(m => m.Role == "user"));
            await window.OpenAsync(other);
            Assert.True(window.CurrentChat.NeedsProviderReview);
        });

    [AvaloniaFact]
    public Task HeldQueueCanBeInspectedButNeedsNewPermissionAfterAProviderChange() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateChat("Paused queue").Id;
            host.Store.EnqueueInput(id, "Keep private", [], "");
            host.Configure(host.Settings with { BaseUrl = "http://localhost:9002/v1", Model = "replacement" });
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            var review = window.ReviewLocalQueueAsync(chat);
            var queue = await ModalAsync(window);
            Assert.Equal("Review queued messages · Hermes", queue.Title);
            Click(queue.Accept);
            await UntilAsync(() => !queue.IsVisible, "Queue did not close.");
            var choice = await ModalAsync(window);
            Assert.Equal("Review provider · Hermes", choice.Title);
            Click(choice.Accept);
            await review;
            Assert.Empty(host.Store.Messages(id));
            Assert.Single(host.Store.QueuedInputs(id));
            Assert.Null(chat.QueuePermit);
            Assert.False(chat.NeedsProviderReview);
            var resume = window.ReviewLocalQueueAsync(chat);
            Click((await ModalAsync(window)).Accept);
            await resume;
            Assert.Empty(host.Store.QueuedInputs(id));
            Assert.Equal("Keep private", Assert.Single(host.Store.Messages(id), m => m.Role == "user").Content);
        });
}
