using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task LocalQueueSendsInOrderAndRetainsTheUnsentDraftAcrossNavigation() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "Pause to add more work";
        var sending = window.SendAsync();
        await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        await UntilAsync(() => chat.CanSteer, "Initial turn did not commit.");
        Assert.Equal("Queue", chat.QueueLabel);
        chat.Draft = "Explain the diagram";
        chat.Files.Add(DraftImage);
        await window.QueueLocalDraftAsync(chat);
        Assert.Empty(chat.Files);
        Assert.Empty(chat.Draft);
        chat.Draft = "List next steps";
        await window.QueueLocalDraftAsync(chat);
        Assert.Equal("Queue · 2", chat.QueueLabel);
        Frame(window, "local-queue");
        chat.Draft = "Do not send yet";
        await window.FreshAsync();
        var other = window.CurrentChat;
        other.Draft = "Other chat draft";
        provider.Finish.TrySetResult();
        await sending;
        Assert.Null(chat.Warning);
        Assert.Same(other, window.CurrentChat);
        Assert.Equal("Other chat draft", other.Draft);
        Assert.Empty(window.Host.Store.QueuedInputs(chat.Id!));
        var users = window.Host.Store.Messages(chat.Id!).Where(m => m.Role == "user").ToList();
        Assert.Equal(["Pause to add more work", "Explain the diagram", "List next steps"], users.Select(m => m.Content));
        Assert.Equal(DraftImage, Assert.Single(users[1].Attachments!));
        await window.OpenAsync(chat.Id!);
        Assert.Equal("Do not send yet", window.CurrentChat.Draft);
        Assert.Null(window.CurrentChat.QueueLabel);
    }, host => host.Configure(host.Settings with { Vision = true }));

    [AvaloniaFact]
    public async Task LocalQueueStopsAndReopensOnHoldUntilReviewed()
    {
        var location = Directory.CreateTempSubdirectory("HermesDesktopQueue-");
        try
        {
            var profile = new Profile(location.FullName);
            var first = await LaunchDraftWindowAsync(profile);
            first.Host.Configure(first.Host.Settings with { Model = "local-model", Vision = true });
            var id = first.Host.CreateChat("Queued work").Id;
            await first.OpenAsync(id);
            var chat = first.CurrentChat;
            chat.Draft = "Pause for restart";
            var sending = first.SendAsync();
            await UntilAsync(() => chat.CanSteer, "Initial turn did not commit.");
            chat.Draft = "Inspect after review";
            chat.Files.Add(DraftImage);
            await first.QueueLocalDraftAsync(chat);
            await first.StopAsync();
            await sending;
            Assert.Equal("Held · 1", chat.QueueLabel);
            first.Close();
            await UntilAsync(() => !first.IsVisible, "Initial desktop did not close.");
            var next = await LaunchDraftWindowAsync(profile);
            var recovered = next.CurrentChat;
            Assert.Equal("Held · 1", recovered.QueueLabel);
            Assert.Equal("Inspect after review", Assert.Single(recovered.LocalQueue).Text);
            Assert.Single(recovered.Items, m => m.IsUser);
            recovered.Draft = "Fresh message";
            await next.SendAsync();
            Assert.Equal("Fresh message", recovered.Draft);
            Assert.Contains("held queue", recovered.Warning);
            var pending = next.ReviewLocalQueueAsync(recovered);
            var view = await ModalAsync(next);
            Frame(view, "queue-review");
            Click(view.Cancel);
            await pending;
            Assert.Single(next.Host.Store.QueuedInputs(id));
            Assert.Equal("Held · 1", recovered.QueueLabel);
            pending = next.ReviewLocalQueueAsync(recovered);
            Click((await ModalAsync(next)).Accept);
            await pending;
            Assert.Null(recovered.Warning);
            Assert.Equal("Fresh message", recovered.Draft);
            Assert.Empty(next.Host.Store.QueuedInputs(id));
            var receipt = next.Host.Store.Messages(id).Single(m => m.Content == "Inspect after review");
            Assert.Equal(DraftImage, Assert.Single(receipt.Attachments!));
            next.Close();
            await UntilAsync(() => !next.IsVisible, "Second desktop did not close.");
        }
        finally { location.Delete(true); }
    }

    [AvaloniaFact]
    public Task LocalQueueReviewEditsReordersAndRemovesBeforeSending() => WithWindowAsync(async (window, _) =>
    {
        var store = window.Host.Store;
        var id = window.Host.CreateChat("Review order").Id;
        store.EnqueueInput(id, "First", []);
        store.EnqueueInput(id, "Second", []);
        await window.OpenAsync(id);
        var pending = window.ReviewLocalQueueAsync(window.CurrentChat);
        var review = await ModalAsync(window);
        review.UpdateLayout();
        Click(review.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "Move first"));
        await UntilAsync(() => !review.IsVisible, "Old queue view remained after reordering.");
        review = await ModalAsync(window);
        review.UpdateLayout();
        Assert.Equal("Second", store.QueuedInputs(id)[0].Text);
        Click(review.GetVisualDescendants().OfType<Button>().First(b => b.Content is "Edit"));
        await UntilAsync(() => review.OwnedWindows.Any(w => w.IsVisible), "Missing edit dialog.");
        var editor = review.OwnedWindows.OfType<Hermes.Desktop.Views.Sheet>().Single();
        editor.Form.Children.OfType<TextBox>().Single().Text = "Updated";
        Click(editor.Accept);
        await UntilAsync(() => !review.IsVisible, "Edit did not close.");
        review = await ModalAsync(window);
        review.UpdateLayout();
        Click(review.GetVisualDescendants().OfType<Button>().Last(b => b.Content is "Remove"));
        await UntilAsync(() => !review.IsVisible, "Removal did not refresh the preview.");
        Assert.Equal("Updated", Assert.Single(store.QueuedInputs(id)).Text);
        Click((await ModalAsync(window)).Accept);
        await pending;
        Assert.Empty(store.QueuedInputs(id));
        Assert.Equal("Updated", Assert.Single(store.Messages(id), m => m.Role == "user").Content);
    });

    [AvaloniaFact]
    public Task LocalQueuePausesWhenTheDestinationChangesDuringTheActiveTurn() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "Pause to change";
        var sending = window.SendAsync();
        await UntilAsync(() => chat.CanSteer, "Initial turn did not commit.");
        chat.Draft = "Keep for original endpoint";
        await window.QueueLocalDraftAsync(chat);
        window.Host.Configure(window.Host.Settings with { BaseUrl = "https://changed.example.invalid" });
        provider.Finish.TrySetResult();
        await sending;
        Assert.Equal("Held · 1", chat.QueueLabel);
        Assert.Contains("changed", chat.Warning);
        Assert.Single(window.Host.Store.QueuedInputs(chat.Id!));
        Assert.Single(window.Host.Store.Messages(chat.Id!), m => m.Role == "user");
    });

    [AvaloniaFact]
    public Task LocalQueueDeclinesSlashCommandsAndNeverDropsAnUnacceptedInput() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "Pause before queue";
        var sending = window.SendAsync();
        await UntilAsync(() => chat.CanSteer, "Initial turn did not commit.");
        chat.Draft = "/retry";
        await Assert.ThrowsAsync<InvalidOperationException>(() => window.QueueLocalDraftAsync(chat));
        Assert.Equal("/retry", chat.Draft);
        chat.Draft = "Missing vision";
        chat.Files.Add(DraftImage);
        await Assert.ThrowsAsync<InvalidOperationException>(() => window.QueueLocalDraftAsync(chat));
        Assert.Equal("Missing vision", chat.Draft);
        Assert.Single(chat.Files);
        Assert.Empty(window.Host.Store.QueuedInputs(chat.Id!));
        chat.Files.Clear();
        provider.Finish.TrySetResult();
        await sending;
    });
}
