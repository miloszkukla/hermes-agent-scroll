using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.Views;
using Hermes.Gateway;
using Hermes.Server;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static readonly ChatAttachment DraftImage = new("clipboard.gif", "image/gif", "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");

    private static async Task<MainWindow> LaunchDraftWindowAsync(Profile profile)
    {
        var host = new AgentHost(profile, _ => new FixtureProvider());
        var window = new MainWindow(host);
        window.Show();
        await UntilAsync(() => !string.IsNullOrEmpty(window.ChatCount.Text) || window.CurrentChat.HasWarning,
            "The main window did not finish loading.");
        Assert.Null(window.CurrentChat.Warning);
        return window;
    }

    private static async Task CloseWithDraftsAsync(MainWindow window, bool save)
    {
        window.Close();
        var sheet = await ModalAsync(window);
        Assert.Equal("Unsent drafts · Hermes", sheet.Title);
        Click(save ? sheet.Accept : sheet.Actions.Children.OfType<Button>().Single(b => b.Content is "Discard"));
        await UntilAsync(() => !window.IsVisible || sheet.Error.IsVisible, "The window did not shut down.");
        Assert.False(sheet.Error.IsVisible, sheet.Error.Text);
    }

    [AvaloniaFact]
    public async Task ClosingRequiresConsentAndRestoresLocalAttachmentsInTheRightTabs()
    {
        var root = Directory.CreateTempSubdirectory("HermesDraft-");
        try
        {
            var profile = new Profile(root.FullName);
            var first = await LaunchDraftWindowAsync(profile);
            var id = first.Host.CreateChat("Project notes").Id;
            await first.OpenAsync(id);
            first.CurrentChat.Draft = "Existing chat draft";
            first.CurrentChat.Files.Add(DraftImage);
            await first.FreshAsync();
            first.CurrentChat.Draft = "New chat draft";
            first.CurrentChat.Files.Add(DraftImage with { Name = "second.gif" });
            first.Close();
            var ask = await ModalAsync(first);
            Frame(ask, "save-drafts");
            Click(ask.Cancel);
            await UntilAsync(() => !ask.IsVisible, "Cancel did not dismiss the sheet.");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(first.IsVisible);
            Assert.False(File.Exists(Path.Combine(profile.Home, "desktop-drafts.db")));
            Assert.Equal("New chat draft", first.CurrentChat.Draft);
            Assert.Equal("second.gif", Assert.Single(first.CurrentChat.Files).Name);
            await CloseWithDraftsAsync(first, save: true);

            var second = await LaunchDraftWindowAsync(profile);
            Assert.Equal("New chat draft", second.CurrentChat.Draft);
            Assert.Equal("second.gif", Assert.Single(second.CurrentChat.Files).Name);
            await second.OpenAsync(id);
            Assert.Equal("Existing chat draft", second.CurrentChat.Draft);
            Assert.Equal(DraftImage, Assert.Single(second.CurrentChat.Files));
            Assert.Empty(second.Host.Store.Messages(id));
            await CloseWithDraftsAsync(second, save: false);

            var last = await LaunchDraftWindowAsync(profile);
            Assert.Equal("Existing chat draft", last.CurrentChat.Draft);
            Assert.Empty(last.CurrentChat.Files);
            last.Close();
            await UntilAsync(() => !last.IsVisible, "The window did not shut down.");
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public Task LocalDraftSaveFailureCancelsCloseAndKeepsTheEditor() => WithWindowAsync(async (window, _) =>
    {
        string path = window.Host.Profile.DraftPath;
        Directory.CreateDirectory(path);
        try
        {
            window.CurrentChat.Draft = "Must stay in the composer.";
            window.Close();
            await UntilAsync(() => window.CurrentChat.HasWarning, "The failed draft save was ignored.");
            Assert.Contains("Could not save your draft", window.CurrentChat.Warning);
            Assert.True(window.IsVisible);
            Assert.Equal("Must stay in the composer.", window.Chat.Composer.Text);
        }
        finally { Directory.Delete(path); }
        await window.FreshAsync();
        Assert.Equal("Must stay in the composer.", window.Host.Profile.ReadDraft());
    });

    [AvaloniaFact]
    public async Task GatewayRestoresUnsentTextAndImagesOnlyForTheirConnectionAndConversation()
    {
        var root = Directory.CreateTempSubdirectory("HermesRemoteDraft-");
        var profile = new Profile(root.FullName);
        var remote = new AgentHost(new Profile(root.FullName, "api"), _ => new FixtureProvider());
        remote.Configure(new Preferences { Model = "server-fixture" });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        string key = Guid.NewGuid().ToString("N");
        var server = HermesApi.RunCoreAsync(remote, key, 0, stop.Token, started: uri => ready.TrySetResult(uri));
        try
        {
            var origin = await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
            var first = await LaunchDraftWindowAsync(profile);
            var client = new GatewayClient();
            await client.ConnectNativeAsync(origin, key, Token);
            string scope = client.ConnectionScope;
            Assert.DoesNotContain(key, scope);
            await first.UseGatewayAsync(client);
            var id = (await client.CreateAsync(cancellationToken: Token)).Id;
            await first.OpenAsync(id);
            first.CurrentChat.Draft = "Pending for this server.";
            first.CurrentChat.Files.Add(DraftImage);
            await first.FreshAsync();
            first.CurrentChat.Draft = "Pending new remote chat.";
            await CloseWithDraftsAsync(first, save: true);
            Assert.Null(SavedInputs.Take(profile, "another-server", "chat", id));
            Assert.Null(SavedInputs.Take(new Profile(root.FullName, "other"), scope, "chat", id));
            var second = await LaunchDraftWindowAsync(profile);
            Assert.Empty(second.CurrentChat.Draft);
            Assert.Empty(second.CurrentChat.Files);
            var next = new GatewayClient();
            await next.ConnectNativeAsync(origin, key, Token);
            Assert.Equal(scope, next.ConnectionScope);
            await second.UseGatewayAsync(next);
            Assert.Equal("Pending new remote chat.", second.CurrentChat.Draft);
            await second.OpenAsync(id);
            Assert.Equal("Pending for this server.", second.CurrentChat.Draft);
            Assert.Equal(DraftImage, Assert.Single(second.CurrentChat.Files));
            Assert.Empty(remote.Store.Messages(id));
            await CloseWithDraftsAsync(second, save: false);
        }
        finally
        {
            await stop.CancelAsync();
            await server.WaitAsync(TimeSpan.FromSeconds(25), Token);
            remote.Dispose();
            root.Delete(true);
        }
    }

    [Fact]
    public void DraftBatchIsAtomicAndConcurrentWindowsCannotReplaceEachOthersInputs()
    {
        var root = Directory.CreateTempSubdirectory("HermesDraftConflict-");
        try
        {
            var profile = new Profile(root.FullName);
            var original = new SavedInput("chat", "one", "original", [DraftImage], false);
            SavedInputs.Save(profile, "test", [original]);
            Assert.Throws<IOException>(() => SavedInputs.Save(profile, "test",
                [original with { Id = "two" }, original with { Text = "conflict" }]));
            Assert.Null(SavedInputs.Take(profile, "test", "chat", "two"));
            Assert.Null(SavedInputs.Take(profile, "test", "room", "one"));
            var loaded = SavedInputs.Take(profile, "test", "chat", "one")!;
            Assert.Equal("original", loaded.Text);
            Assert.Equal(DraftImage, Assert.Single(loaded.Files));
            Assert.Null(SavedInputs.Take(profile, "test", "chat", "one"));
        }
        finally { root.Delete(true); }
    }
}
