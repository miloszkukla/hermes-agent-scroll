using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.Gateway;
using Hermes.Server;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task DesktopSessionCommandsUseOnlyTheSelectedNativeOwner() =>
        WithWindowAsync(async (window, _) =>
        {
            var local = window.Host.Sessions.New("Release chat");
            string root = window.Host.Profile.Root;
            using var remote = new AgentHost(new Profile(root, "selection"), _ => new FixtureProvider());
            remote.Configure(new Preferences { Model = "server-fixture" });
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
            string key = Guid.NewGuid().ToString("N");
            var server = HermesApi.RunCoreAsync(remote, key, 0, stop.Token, started: uri => ready.TrySetResult(uri));
            try
            {
                if (await Task.WhenAny(ready.Task, server).WaitAsync(TimeSpan.FromSeconds(30), Token) == server)
                    await server;
                var client = new GatewayClient();
                await client.ConnectNativeAsync(await ready.Task.WaitAsync(Token), key, Token);
                await window.UseGatewayAsync(client);
                Assert.True(client.SupportsExclusiveCreate);
                window.CurrentChat.Draft = "/new Release chat";
                await window.SendAsync();
                var parent = window.CurrentChat;
                Assert.Null(parent.Warning);
                Assert.Equal("Release chat", parent.Title);
                Assert.NotEqual(local.Id, parent.Id);
                parent.Draft = "Summarize the deployment";
                await window.SendAsync();
                await UntilAsync(() => !parent.Busy && parent.Items.Count >= 2, "No answer from the selected owner.");
                int count = remote.Store.Messages(parent.Id!).Count;
                parent.Draft = "/fork --here Test build";
                await window.SendAsync();
                var child = window.CurrentChat;
                Assert.NotSame(parent, child);
                Assert.Equal("Test build", child.Title);
                Assert.Equal(parent.Id, remote.Store.Get(child.Id!)!.ParentId);
                child.Draft = "/rename Alternate build";
                await window.SendAsync();
                Assert.Equal("Alternate build", child.Title);
                child.Draft = "/new Release chat";
                await window.SendAsync();
                Assert.True(child.HasWarning);
                Assert.Same(child, window.CurrentChat);
                child.Draft = "/resume";
                var browsing = window.SendAsync();
                var picker = await ModalAsync(window);
                await UntilAsync(() => ChatChoices(picker).Length == 2, "No gateway selection.");
                Click(ChatChoices(picker).Single(b => AutomationProperties.GetName(b)!.EndsWith("Release chat", StringComparison.Ordinal)));
                await browsing;
                Assert.Same(parent, window.CurrentChat);
                Assert.Equal(count, remote.Store.Messages(parent.Id!)!.Count);
                parent.Draft = "/resume Alternate build";
                await window.SendAsync();
                Assert.Same(child, window.CurrentChat);
                child.Draft = "/save html";
                await window.SendAsync();
                Assert.Contains("private", child.Warning);
                Assert.Equal(local.Id, Assert.Single(window.Host.Store.List()).Id);
                Assert.Empty(window.Host.Store.Messages(local.Id));
                Assert.Equal(count, remote.Store.Messages(parent.Id!).Count);
                child.Draft = "";
            }
            finally
            {
                stop.Cancel();
                await server.WaitAsync(TimeSpan.FromSeconds(30), Token);
            }
        });

    private static Button[] ChatChoices(Sheet sheet)
    {
        sheet.UpdateLayout();
        return sheet.GetVisualDescendants().OfType<Button>().Where(b =>
            AutomationProperties.GetName(b)?.StartsWith("Open chat ", StringComparison.Ordinal) == true).ToArray();
    }

    [AvaloniaTheory]
    [InlineData("/branch Release copy")]
    [InlineData("/fork --here Release copy")]
    public Task DesktopSessionNamesAndBranchesPreserveSourceIdentityAndKeepFilesWithTheirChat(string command) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            window.CurrentChat.Draft = "/new Release plan";
            await window.SendAsync();
            var source = window.CurrentChat;
            string id = source.Id!;
            Assert.Equal("Release plan", source.Title);
            Assert.Equal(host.Settings.Workspace, source.Workspace);
            Assert.Empty(host.Store.Messages(id));
            source.Draft = "Summarize the tests";
            await window.SendAsync();
            Assert.Equal("Release plan", source.Title);
            source.Files.Add(DraftImage);
            source.Draft = command;
            await window.SendAsync();
            var branch = window.CurrentChat;
            Assert.NotEqual(id, branch.Id);
            Assert.Equal("Release copy", branch.Title);
            Assert.Equal(id, host.Store.Get(branch.Id!)!.ParentId);
            Assert.Equal(source.Workspace, branch.Workspace);
            Assert.Empty(branch.Files);
            Assert.Equal(DraftImage, Assert.Single(source.Files));
            Assert.Equal(host.Store.Messages(id).Select(row => row.Content),
                host.Store.Messages(branch.Id!).Select(row => row.Content));
            branch.Draft = "/title Revised release";
            await window.SendAsync();
            Assert.Equal("Revised release", branch.Title);
            branch.Draft = "/resume Release plan";
            await window.SendAsync();
            Assert.Equal(id, window.CurrentChat.Id);
            Assert.Equal(DraftImage, Assert.Single(window.CurrentChat.Files));
            window.CurrentChat.Files.Clear();
            window.CurrentChat.Draft = "/fork Revised release";
            await window.SendAsync();
            Assert.Equal(id, window.CurrentChat.Id);
            Assert.Equal("/fork Revised release", window.CurrentChat.Draft);
            Assert.True(window.CurrentChat.HasWarning);
            Assert.Equal(2, host.Store.List().Count);
        }, ConfigureProject);

    [AvaloniaFact]
    public Task DesktopSessionExplicitNewChatTitleStaysAfterTheFirstPromptAndDuplicateIsRefused() =>
        WithWindowAsync(async (window, _) =>
        {
            window.CurrentChat.Draft = "/reset New chat";
            await window.SendAsync();
            var chat = window.CurrentChat;
            Assert.NotNull(chat.Id);
            chat.Draft = "Suppress automatic naming";
            await window.SendAsync();
            Assert.Equal("New chat", chat.Title);
            Assert.Equal("New chat", window.Host.Store.Get(chat.Id!)!.Title);
            chat.Draft = "/new new CHAT";
            await window.SendAsync();
            Assert.Same(chat, window.CurrentChat);
            Assert.Equal("/new new CHAT", chat.Draft);
            Assert.True(chat.HasWarning);
            Assert.Single(window.Host.Store.List());
        });

    [AvaloniaTheory]
    [InlineData("/ne", "")]
    [InlineData("/", "")]
    [InlineData("Remember the open issue", "Remember the open issue")]
    [InlineData("/note", "/note")]
    public Task DesktopSessionDropsOnlyTheSavedPrefixOfASuccessfulCommand(string saved, string expected) =>
        WithWindowAsync(async (window, _) =>
        {
            var source = window.Host.Sessions.New("Source");
            window.Host.Store.SaveDraft(source.Id, saved);
            await window.OpenAsync(source.Id);
            var chat = window.CurrentChat;
            Assert.Equal(saved, chat.Draft);
            chat.Draft = "/new Target";
            await window.SendAsync();
            Assert.Equal("Target", window.CurrentChat.Title);
            Assert.Equal(expected, chat.Draft);
            Assert.Equal(expected, window.Host.Store.Get(source.Id)!.Draft);
        });

    [AvaloniaFact]
    public Task DesktopSessionResumeNumberAlwaysUsesThePreviouslyDisplayedId() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var older = host.Sessions.New("Report", host.Settings.Workspace, "model-for-report", "Private saved draft");
            host.Store.Append(older.Id, new("user", "Review coverage for the second build"));
            var later = host.Sessions.New("Performance");
            host.Store.Append(later.Id, new("user", "Benchmark the cold start"));
            var chat = window.CurrentChat;
            chat.Draft = "/resume 1";
            await window.SendAsync();
            Assert.Contains("displayed list", chat.Warning);
            Assert.Same(chat, window.CurrentChat);
            chat.Draft = "/resume";
            var opening = window.SendAsync();
            var sheet = await ModalAsync(window);
            await UntilAsync(() => ChatChoices(sheet).Length == 2, "Two chats should be available.");
            var rows = ChatChoices(sheet);
            int selected = Array.FindIndex(rows, row => AutomationProperties.GetName(row)!.EndsWith("Report", StringComparison.Ordinal)) + 1;
            Assert.True(selected > 0);
            Assert.DoesNotContain(sheet.GetVisualDescendants().OfType<TextBlock>(),
                b => b.Text?.Contains("Private saved draft") == true);
            Frame(sheet, "resume-chats");
            Click(sheet.Cancel);
            await opening;
            Assert.Same(chat, window.CurrentChat);
            host.Sessions.New("Unrelated newer session");
            chat.Draft = "/resume " + selected;
            await window.SendAsync();
            Assert.Equal(older.Id, window.CurrentChat.Id);
            Assert.Equal("model-for-report", window.CurrentChat.Model);
            Assert.Equal(older.Workspace, window.CurrentChat.Workspace);
            Assert.Equal("Private saved draft", window.CurrentChat.Draft);
            Assert.Single(window.CurrentChat.Items);
        }, ConfigureProject);

    [AvaloniaTheory]
    [InlineData("archive")]
    [InlineData("rename")]
    [InlineData("append")]
    [InlineData("delete")]
    public Task DesktopSessionRejectsChangedRowsWithoutLeavingTheComposer(string action) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var target = host.Sessions.New("Research");
            host.Store.Append(target.Id, new("user", "Locate the archived releases"));
            var chat = window.CurrentChat;
            chat.Draft = "/resume search archived releases";
            var pending = window.SendAsync();
            var picker = await ModalAsync(window);
            await UntilAsync(() => ChatChoices(picker).Length == 1, "Saved message did not match.");
            switch (action)
            {
                case "archive": host.ArchiveChat(target.Id, true); break;
                case "rename": host.Store.Rename(target.Id, "Changed"); break;
                case "append": host.Store.Append(target.Id, new("assistant", "Another response")); break;
                case "delete": host.Store.Delete(target.Id); break;
            }
            Click(Assert.Single(ChatChoices(picker)));
            await pending;
            Assert.Same(chat, window.CurrentChat);
            Assert.Equal("/resume search archived releases", chat.Draft);
            Assert.True(chat.HasWarning);
        });

    [AvaloniaFact]
    public Task DesktopSessionBrowseCanLoadMoreAndSearchWithoutChangingAnUnsentDraft() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            for (int i = 0; i < 13; i++) host.Sessions.New("Draft " + i);
            var target = host.Sessions.New("Notes for approval");
            var chat = window.CurrentChat;
            chat.Draft = "/resume";
            var open = window.SendAsync();
            var picker = await ModalAsync(window);
            await UntilAsync(() => ChatChoices(picker).Length == 10, "No first page.");
            Click(ButtonNamed(picker, "More chats"));
            await UntilAsync(() => ChatChoices(picker).Length == 14, "No second page.");
            Assert.Equal(14, ChatChoices(picker).Select(b => AutomationProperties.GetName(b)).Distinct().Count());
            var search = Assert.Single(picker.GetVisualDescendants().OfType<TextBox>());
            search.Text = "approval";
            Click(ButtonNamed(picker, "Search"));
            await UntilAsync(() => ChatChoices(picker).Length == 1, "Search did not narrow the list.");
            host.Store.SaveDraft(target.Id, "Written from another client");
            Click(Assert.Single(ChatChoices(picker)));
            await open;
            Assert.Equal(target.Id, window.CurrentChat.Id);
            Assert.Equal("Written from another client", window.CurrentChat.Draft);
            Assert.Empty(host.Store.Messages(target.Id));
        });
}
