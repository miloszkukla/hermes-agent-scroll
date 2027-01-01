using Avalonia.Headless.XUnit;
using Hermes.Application;
using Hermes.Storage;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task LocalObserverFollowsCommittedRowsWhileTheOwnerKeepsControlOfTheTurn() =>
        WithWindowAsync(async (window, _) =>
        {
            var provider = new FixtureProvider();
            using var peer = new AgentHost(window.Host.Profile, _ => provider);
            var id = peer.CreateChat().Id;
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            chat.Draft = "A private draft for later";
            var running = peer.SendAsync(id, "Pause for observation", cancellationToken: Token);
            try
            {
                await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
                await UntilAsync(() => chat.WorkingElsewhere && chat.Items.Count == 1, "The active turn did not appear.");
                Assert.False(window.Chat.SendButton.IsEnabled);
                Assert.False(chat.CanSteer);
                Assert.False(chat.Busy);
                Assert.Equal("Pause for observation", Assert.Single(chat.Items).Text);
                Assert.Equal("Pause for observation", chat.Title);
                Assert.Equal("A private draft for later", chat.Draft);
                await window.SendAsync();
                Frame(window, "local-observer");
                Assert.Single(peer.Store.Messages(id), m => m.Role == "user");
            }
            finally { provider.Finish.TrySetResult(); }
            await running;
            await UntilAsync(() => !chat.WorkingElsewhere && chat.Items.Count == 2, "The final reply did not appear.");
            var first = chat.Items.First();
            Assert.Equal("Finished", chat.Items.Last().Text);
            Assert.True(window.Chat.SendButton.IsEnabled);
            await window.SendAsync();
            await window.ObservePanesAsync();
            Assert.Same(first, chat.Items.First());
            Assert.Equal(4, chat.Items.Count);
            Assert.Equal(4, chat.Items.Select(row => row.Source.Sequence).Distinct().Count());
            Assert.Equal(2, peer.Store.Messages(id).Count(m => m.Role == "user"));
        });

    [AvaloniaFact]
    public Task BothPanesSeeForeignEditsWithoutLosingSelectionDraftAttachmentsOrQueue() =>
        WithWindowAsync(async (window, _) =>
        {
            var a = window.Host.CreateChat("First").Id;
            var b = window.Host.CreateChat("Second").Id;
            await window.OpenAsync(a);
            var left = window.CurrentChat;
            await window.SplitAsync(b);
            var right = window.CurrentChat;
            Assert.NotSame(left, right);
            right.Draft = "Do not replace";
            right.Files.Add(DraftImage);
            using var peer = new SessionStore(window.Host.Profile.SessionsPath);
            peer.Rename(a, "Renamed");
            peer.SetModel(a, "foreign-model");
            peer.AddUsage(a, 300, 30);
            peer.Append(a, new("user", "One"));
            peer.EnqueueInput(a, "A held input", [], "");
            peer.Append(b, new("assistant", "Two"));
            await UntilAsync(() => right.Items.Count == 1 && left.LocalQueue.Count == 1, "Split views stopped observing.");
            Assert.Equal("Renamed", left.Title);
            Assert.Equal(300, left.InputTokens);
            Assert.Equal("foreign-model", left.Model);
            Assert.Equal("One", Assert.Single(left.Items).Text);
            Assert.Equal("Held · 1", left.QueueLabel);
            Assert.Equal("Two", Assert.Single(right.Items).Text);
            Assert.Same(right, window.CurrentChat);
            Assert.Equal("Do not replace", right.Draft);
            Assert.Equal(DraftImage, Assert.Single(right.Files));
            right.Files.Clear();
            peer.Archive(b, true);
            await UntilAsync(() => right.Archived, "The archive flag did not appear.");
            Assert.False(right.CanPost);
            peer.Archive(b, false);
            await UntilAsync(() => !right.Archived && right.CanPost, "The restored chat is still read-only.");
        });

    [AvaloniaFact]
    public Task ExternalDeletionAllowsExplicitDraftRecoveryWithoutRestoringPrivateHistory() =>
        WithWindowAsync(async (window, _) =>
        {
            var id = window.Host.CreateChat("Disposable").Id;
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            chat.Draft = "Already sent";
            await window.SendAsync();
            chat.Draft = "Unsaved note";
            chat.Files.Add(DraftImage);
            using var peer = new SessionStore(window.Host.Profile.SessionsPath);
            peer.Delete(id);
            await UntilAsync(() => chat.Removed, "Deletion went unnoticed.");
            Assert.True(chat.DraftConflict);
            Assert.False(chat.HasComposer);
            var pending = window.CompareDraftsAsync(chat);
            var review = await ModalAsync(window);
            Click(review.Cancel);
            await pending;
            Assert.True(chat.DraftConflict);
            Assert.Equal("Unsaved note", chat.Draft);
            pending = window.CompareDraftsAsync(chat);
            review = await ModalAsync(window);
            Click(review.Accept);
            await pending;
            var moved = window.CurrentChat;
            Assert.NotEqual(id, moved.Id);
            Assert.Equal("Unsaved note", moved.Draft);
            Assert.Equal(DraftImage, Assert.Single(moved.Files));
            Assert.Empty(peer.Messages(moved.Id!));
            Assert.Null(peer.Get(id));
            Assert.Null(moved.Workspace);
            moved.Files.Clear();
        });
}
