using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.Gateway;
using Hermes.Server;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task<Sheet> ModalAsync(MainWindow window)
    {
        await UntilAsync(() => window.OwnedWindows.OfType<Sheet>().Any(w => w.IsVisible), "No dialog appeared.");
        return Assert.Single(window.OwnedWindows.OfType<Sheet>(), w => w.IsVisible);
    }

    [AvaloniaFact]
    public Task BoardRunRequiresConfirmationAndReturnsForReview() => WithWindowAsync(async (window, _) =>
    {
        var id = window.Host.Board.Create("Review desktop release").Id;
        var cancelled = window.DispatchAsync(window, id, null);
        Click((await ModalAsync(window)).Cancel);
        Assert.False(await cancelled);
        Assert.Empty(window.Host.Store.List());
        var run = window.DispatchAsync(window, id, null);
        var preview = await ModalAsync(window);
        Frame(preview, "board-run");
        Click(preview.Accept);
        await UntilAsync(() => window.OwnedWindows.OfType<Sheet>().Any(s => s.Title == "Agent result · Hermes"),
            "The agent did not finish its task.");
        var result = await ModalAsync(window);
        Frame(result, "board-result");
        Click(result.Cancel);
        Assert.True(await run);
        Assert.Equal("review", window.Host.Board.Details(id).Task.Status);
        Assert.Single(window.Host.Store.List());
    });

    [AvaloniaFact]
    public Task LocalImagePreviewAndClipboardOnlyChangeTheDraft() => WithWindowAsync(async (window, _) =>
    {
        var path = Path.Combine(window.CurrentChat.Workspace!, "icon.png");
        using (var source = AssetLoader.Open(new Uri("avares://Hermes.Desktop/Assets/icon.png")))
        await using (var output = File.Create(path)) await source.CopyToAsync(output, Token);
        await window.ProjectFilesAsync();
        await UntilAsync(() => window.Inspector.GetVisualDescendants().OfType<Button>()
            .Any(b => b.Content is TextBlock { Text: "icon.png" }), "The image was missing from the project file list.");
        var file = window.Inspector.GetVisualDescendants().OfType<Button>().Single(b => b.Content is TextBlock { Text: "icon.png" });
        Click(file);
        await UntilAsync(() => window.Inspector.GetVisualDescendants().OfType<Image>().Any(i => i.Source != null),
            "The local image did not appear.");
        Assert.Empty(window.CurrentChat.Files);
        Frame(window, "file-preview");
        Click(window.Inspector.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Attach"));
        var attached = Assert.Single(window.CurrentChat.Files);
        var preview = window.PreviewAttachmentAsync(attached);
        var sheet = await ModalAsync(window);
        Assert.Contains(sheet.Form.Children.OfType<Image>(), i => i.Source != null);
        Click(sheet.Cancel);
        await preview;
        using var bitmap = new Bitmap(path);
        await window.Clipboard!.SetBitmapAsync(bitmap);
        await window.PasteImageAsync();
        Assert.Equal("clipboard.png", window.CurrentChat.Files.Last().Name);
        Assert.Equal(2, window.CurrentChat.Files.Count);
        Assert.Empty(window.Host.Store.List());
    }, host => host.Configure(host.Settings with
    {
        Workspace = Directory.CreateDirectory(Path.Combine(host.Profile.Root, "images")).FullName
    }));

    [AvaloniaFact]
    public Task TextPreviewsDoNotResolveMarkupAndRejectBadImages() => WithWindowAsync(async (window, _) =>
    {
        var file = new Hermes.Core.ChatAttachment("notes.md", "text/plain", Convert.ToBase64String("![alt](https://example.org/file)"u8));
        var open = window.PreviewAttachmentAsync(file);
        var sheet = await ModalAsync(window);
        Assert.Empty(sheet.Form.GetVisualDescendants().OfType<Image>());
        Assert.Contains(sheet.Form.Children.OfType<SelectableTextBlock>(), t => t.Text!.StartsWith("![alt]"));
        Click(sheet.Cancel);
        await open;
        await Assert.ThrowsAsync<InvalidDataException>(() => window.PreviewAttachmentAsync(file with { MediaType = "image/png" }));
    });

    [AvaloniaFact]
    public Task StartWithProjectDoesNotSendOrChangeProviderDefaults() => WithWindowAsync((window, _) =>
    {
        Assert.Equal("temporary", window.CurrentChat.Model);
        Assert.Equal(Path.GetFullPath("."), window.CurrentChat.Workspace);
        Assert.Null(window.Host.Profile.Load().Workspace);
        Assert.Equal("local-model", window.Host.Profile.Load().Model);
        Assert.Empty(window.Host.Store.List());
        return Task.CompletedTask;
    }, launch: DesktopLaunch.Parse(["--workspace", ".", "--model", "temporary"]));

    [Fact]
    public void StartupRejectsAmbiguousOptions()
    {
        Assert.Throws<ArgumentException>(() => DesktopLaunch.Parse(["--new", "-r", "session"]));
        Assert.Throws<ArgumentException>(() => DesktopLaunch.Parse(["-p", "one", "--profile", "two"]));
        Assert.Throws<ArgumentException>(() => DesktopLaunch.Parse(["--home"]));
        Assert.Throws<ArgumentException>(() => DesktopLaunch.Parse(["--profile", "../other"]));
        Assert.Throws<ArgumentException>(() => DesktopLaunch.Parse(["--workspace", ".", "--session", "missing"]));
        Assert.Equal("two", DesktopLaunch.Parse(["-p", "two", "--session", "trial"]).ProfileName);
    }

    [AvaloniaFact]
    public Task FirstRunOffersSetupAndKeepsTheDraftOnCancel() => WithWindowAsync(async (window, _) =>
    {
        Assert.True(window.Chat.GettingStarted.IsVisible);
        Assert.False(window.Chat.Suggestions.IsVisible);
        Frame(window, "first-run");
        window.CurrentChat.Draft = "A question before setup";
        var send = window.SendAsync();
        var sheet = await ModalAsync(window);
        Assert.Equal("Set up a model · Hermes", sheet.Title);
        Frame(sheet, "model-setup");
        Click(sheet.Cancel);
        await send;
        Assert.Equal("A question before setup", window.CurrentChat.Draft);
        Assert.Empty(window.Host.Store.List());
    }, host => host.Configure(host.Settings with { Model = "" }));

    [AvaloniaFact]
    public Task ActivityTracksTheCurrentSession() => WithWindowAsync(async (window, _) =>
    {
        window.CurrentChat.Draft = "Plan this release";
        await window.SendAsync();
        await window.ShowActivityAsync();
        await UntilAsync(() => window.Inspector.GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Text == "Run the test suite"), "The plan did not appear.");
        Frame(window, "activity");
        await window.FreshAsync();
        Assert.False(window.Inspector.IsVisible);
        await window.ShowActivityAsync();
        Assert.DoesNotContain(window.Inspector.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Run the test suite");
    });

    [AvaloniaFact]
    public Task ReviewSkillShowsContentsBeforeWriting() => WithWindowAsync(async (window, _) =>
    {
        var catalog = window.Host.Library.Skills;
        var origin = Directory.CreateDirectory(Path.Combine(window.Host.Profile.Root, "local-guide"));
        File.WriteAllText(Path.Combine(origin.FullName, "SKILL.md"),
            Hermes.Tools.SkillCatalog.Template("local-guide", "Review the build", "Check the test report."));
        var plan = catalog.PreviewImport(origin.FullName, cancellationToken: Token);
        var review = window.ReviewSkillAsync(plan);
        var sheet = await ModalAsync(window);
        var source = Assert.Single(sheet.Form.Children.OfType<TextBox>());
        Assert.True(source.IsReadOnly);
        Assert.Contains("Check the test report.", source.Text);
        Frame(sheet, "skill-package");
        Click(sheet.Cancel);
        await review;
        Assert.DoesNotContain(catalog.List(), item => item.Name == "local-guide");
        var apply = window.ReviewSkillAsync(plan);
        Click((await ModalAsync(window)).Accept);
        await UntilAsync(() => window.OwnedWindows.OfType<Sheet>().Any(w => w.Title == "Skills · Hermes" && w.IsVisible),
            "The library did not reopen.");
        Click((await ModalAsync(window)).Cancel);
        await apply;
        Assert.Contains("Check the test report.", catalog.Read("local-guide"));
    });

    [AvaloniaFact]
    public Task EditCronOptionsPreservesTimeZoneAndRunLimit() => WithWindowAsync(async (window, _) =>
    {
        var job = window.Host.Routines.Create(new("Briefing", "Write a report", "0 9 * * 1-5", "UTC", Paused: true,
            Repeat: 3, CatchUp: false, GraceMinutes: 45, JitterSeconds: 30));
        var editing = window.EditRoutineAsync(job);
        var sheet = await ModalAsync(window);
        Frame(sheet, "routine");
        sheet.GetVisualDescendants().OfType<TextBox>().Single(b => b.PlaceholderText == "Morning briefing").Text = "Daily briefing";
        Click(sheet.Accept);
        await editing;
        Assert.Equal(job.Draft with { Name = "Daily briefing" }, window.Host.Routines.Get(job.Id)!.Draft);
    });

    [AvaloniaFact]
    public Task LocalIdentityIsPinnedOnFirstTurnAndCanBeReset() => WithWindowAsync(async (window, _) =>
    {
        var profile = window.Host.Profile;
        var identity = window.IdentityAsync(window);
        var sheet = await ModalAsync(window);
        var editor = Assert.Single(sheet.Form.Children.OfType<TextBox>());
        Assert.False(string.IsNullOrWhiteSpace(editor.Text));
        editor.Text = "You are an expert on Nordic wildlife.";
        Frame(sheet, "identity");
        Click(sheet.Accept);
        await identity;
        Assert.Equal(editor.Text, profile.ReadIdentity());
        window.CurrentChat.Draft = "Hello";
        await window.SendAsync();
        var id = window.CurrentChat.Id!;
        Assert.Contains("Nordic wildlife", window.Host.Store.Messages(id)[0].Content);
        var reset = window.IdentityAsync(window);
        var second = await ModalAsync(window);
        Click(second.Actions.Children.OfType<Button>().Single(b => b.Content as string == "Restore default"));
        Click(second.Accept);
        await reset;
        Assert.Null(profile.ReadIdentity());
        window.CurrentChat.Draft = "Continue";
        await window.SendAsync();
        Assert.Contains("Nordic wildlife", window.Host.Store.Messages(id)[0].Content);
        await window.FreshAsync();
        window.CurrentChat.Draft = "A fresh chat";
        await window.SendAsync();
        Assert.DoesNotContain("Nordic wildlife", window.Host.Store.Messages(window.CurrentChat.Id!)[0].Content);
    });

    [AvaloniaFact]
    public Task ProjectPickerLimitsSearchWithoutChangingChatWorkspace() => WithWindowAsync(async (window, _) =>
    {
        var selected = window.FilterProjectsAsync();
        var sheet = await ModalAsync(window);
        var list = Assert.Single(sheet.Form.Children.OfType<ListBox>());
        list.SelectedItem = list.Items.Cast<string>().Single(s => s.Contains("beech"));
        Click(sheet.Accept);
        await selected;
        Assert.Contains("beech", window.ListTitle.Text);
        Assert.Equal(1, window.Recent.ItemCount);
        Assert.Null(window.CurrentChat.Workspace);
        Frame(window, "projects");
    }, host =>
    {
        host.CreateChat("Study nesting birds", Path.Combine(host.Profile.Root, "beech"));
        host.CreateChat("Observe pollinators", Path.Combine(host.Profile.Root, "willow"));
        host.CreateChat("Unassigned");
    });

    [AvaloniaFact]
    public Task InspectingMessagingDoesNotStartBots() => WithWindowAsync(async (window, _) =>
    {
        var home = window.Host.Profile.Home;
        var dialog = window.MessagingAsync();
        var sheet = await ModalAsync(window);
        Assert.Contains(sheet.Form.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == "STOPPED");
        Assert.Contains(sheet.Actions.Children.OfType<Button>(), b => b.Content as string == "Start bots");
        Frame(sheet, "messaging");
        Click(sheet.Cancel);
        await dialog;
        Assert.False(File.Exists(Path.Combine(home, "messaging.db")));
        await window.SwitchProfileAsync("second");
        Assert.Equal("second", window.Host.Profile.Name);
        Assert.DoesNotContain("selected", window.BotsButton.Classes);
    });

    [AvaloniaFact]
    public Task DesktopPrivateCompletionStagesAnOperatorChoiceWithoutExecuting() => WithWindowAsync((window, _) =>
    {
        window.Chat.Composer.Focus();
        foreach (var name in new[] { "browser", "busy", "reasoning", "fast", "toolsets", "mcp", "reload", "usage",
            "verbose", "blueprint", "worktree", "platforms", "live", "handoff", "autoprune", "plugins", "billing" })
        {
            window.CurrentChat.Draft = "";
            window.KeyTextInput("/" + name[..^1]);
            Assert.True(window.Chat.Completions.IsOpen, name);
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Assert.Equal("/" + name + " ", window.Chat.Composer.Text);
            Assert.False(window.Chat.Completions.IsOpen);
            Assert.Empty(window.OwnedWindows);
        }
        Assert.Empty(window.Host.Store.List());
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task ComposeCommandFromKeyboardWithoutSending() => WithWindowAsync((window, _) =>
    {
        window.Chat.Composer.Focus();
        window.KeyTextInput("/mod");
        Assert.True(window.Chat.Completions.IsOpen);
        Frame(window, "autocomplete");
        window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Assert.Equal("/model ", window.Chat.Composer.Text);
        Assert.False(window.Chat.Completions.IsOpen);
        Assert.Empty(window.Host.Store.List());
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task RichTextRendersTablesAndRequiresExplicitWebLinkReview() => WithWindowAsync(async (window, _) =>
    {
        var chat = window.CurrentChat;
        chat.Commit(new("assistant", """
            ## Build status

            | Target | Status |
            | --- | --- |
            | Desktop | **Passed** |
            | Terminal | Passed |

            - [x] Assemble the build
            - [ ] Review the [documentation](https://example.org/docs)

            ![External image](https://example.org/image.png)
            """));
        Frame(window, "markdown");
        var view = Assert.Single(window.Chat.Transcript.GetVisualDescendants().OfType<MarkdownView>(),
            item => item.IsEffectivelyVisible && item.Markdown != null);
        var table = view.Children.OfType<ScrollViewer>().Single();
        Assert.Equal(6, Assert.IsType<Grid>(table.Content).Children.Count);
        Assert.Empty(view.GetVisualDescendants().OfType<Image>());
        var link = Assert.Single(view.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "↗");
        Click(link);
        var sheet = await ModalAsync(window);
        Assert.Contains(sheet.Form.Children.OfType<TextBlock>(), label => label.Text == "example.org");
        Click(sheet.Cancel);
        Assert.Null(MarkdownView.LinkTarget("file:///private"));
        Assert.Null(MarkdownView.LinkTarget("https://name:secret@example.com"));
        Assert.Null(MarkdownView.LinkTarget("javascript:alert()"));
    });

    [AvaloniaFact]
    public Task SwitchingAndClosingTabsDoesNotDiscardSavedHistory() => WithWindowAsync(async (window, _) =>
    {
        Assert.Single(window.Tabs.Children);
        window.CurrentChat.Draft = "First chat";
        await window.SendAsync();
        var first = window.CurrentChat.Id;
        Assert.Single(window.Tabs.Children);
        await window.FreshAsync();
        window.CurrentChat.Draft = "Independent draft";
        Assert.Equal(2, window.Tabs.Children.Count);
        await window.NextTabAsync(1);
        Assert.Equal(first, window.CurrentChat.Id);
        await window.NextTabAsync(-1);
        Assert.Equal("Independent draft", window.Chat.Composer.Text);
        Frame(window, "tabs");
        await window.CloseCurrentTabAsync();
        Assert.Equal(first, window.CurrentChat.Id);
        Assert.Single(window.Tabs.Children);
        await window.CloseCurrentTabAsync();
        Assert.Equal("Independent draft", window.CurrentChat.Draft);
        Assert.NotNull(window.Host.Store.Get(first!));
        Assert.Single(window.Tabs.Children);
    });

    [AvaloniaFact]
    public Task InteractiveApproveDenyAndUndo() => WithWindowAsync(async (window, _) =>
    {
        var path = Path.Combine(window.CurrentChat.Workspace!, "note.md");
        window.CurrentChat.Draft = "Write test note";
        var denied = window.SendAsync();
        var deny = await ModalAsync(window);
        Assert.Equal("Deny", deny.Cancel.Content);
        Frame(deny, "approval");
        Assert.False(File.Exists(path));
        Click(deny.Cancel);
        await denied;
        Assert.False(File.Exists(path));
        Assert.Contains(window.CurrentChat.Items, item => item.IsError && item.IsTool);
        window.CurrentChat.Draft = "Write test note";
        var allowed = window.SendAsync();
        Click((await ModalAsync(window)).Accept);
        await allowed;
        Assert.Equal("A local note", File.ReadAllText(path));
        var undo = window.CheckpointsAsync(true);
        var review = await ModalAsync(window);
        Frame(review, "undo");
        Assert.True(File.Exists(path));
        Click(review.Accept);
        await undo;
        Assert.False(File.Exists(path));
        Assert.Empty(window.Host.Checkpoints(window.CurrentChat.Id!));
    }, host => host.Configure(host.Settings with
    {
        Workspace = Directory.CreateDirectory(Path.Combine(host.Profile.Root, "project")).FullName
    }));

    [AvaloniaFact]
    public Task ReviewRequiresConfirmationForProviderAndMemoryWrite() => WithWindowAsync(async (window, provider) =>
    {
        window.CurrentChat.Draft = "Please use metric units in measurements.";
        await window.SendAsync();
        provider.SuggestMemory = true;
        var review = window.LearnAsync(null);
        Click((await ModalAsync(window)).Accept);
        var confirm = await ModalAsync(window);
        Assert.Empty(window.Host.Library.Memory.Read("user"));
        Frame(confirm, "learning");
        Click(confirm.Accept);
        await review;
        Assert.Contains("Prefers metric units.", window.Host.Library.Memory.Read("user"));
    });

    [AvaloniaFact]
    public Task SteerWhileStreamingPreservesSubsequentEdit() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "Pause to steer";
        var sending = window.SendAsync();
        await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        await UntilAsync(() => chat.CanSteer, "Steering did not become available.");
        chat.Draft = "Use metric units";
        Assert.True(window.Chat.SteerButton.IsEnabled);
        var follow = window.SteerAsync();
        Assert.Equal("Use metric units", chat.Draft);
        chat.Draft = "Unsent next draft";
        provider.Finish.TrySetResult();
        await Task.WhenAll(follow, sending);
        Assert.False(chat.Submitting);
        Assert.Equal("Unsent next draft", window.Chat.Composer.Text);
        Assert.Single(chat.Items, item => item.Text == "Use metric units");
        Assert.Equal(FixtureProvider.Reply, chat.Items.Last().Text);
        Assert.False(window.Chat.SteerButton.IsVisible);
    });

    [AvaloniaFact]
    public Task ChartsShowActualModelAndRange() => WithWindowAsync(async (window, _) =>
    {
        var row = window.Host.CreateChat("Sample analysis");
        for (int day = 0; day < 14; day++)
            window.Host.Store.AddUsage(row.Id, 40 + day * day, 13 + day, "local-model", 5, DateTimeOffset.UtcNow.AddDays(-day));
        var usage = window.UsageAsync();
        var sheet = await ModalAsync(window);
        Frame(sheet, "usage");
        Assert.Contains(sheet.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "local-model");
        var period = sheet.GetVisualDescendants().OfType<ComboBox>().Single();
        period.SelectedIndex = 0;
        await UntilAsync(() => sheet.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.StartsWith("7 recorded") == true),
            "The seven-day range did not filter the report.");
        Click(sheet.Cancel);
        await usage;
    });

    [AvaloniaFact]
    public Task NativeWebSocketOwnerCommitsSteeringExactlyOnce() => WithWindowAsync(async (window, _) =>
    {
        var provider = new FixtureProvider();
        using var remote = new AgentHost(new Profile(window.Host.Profile.Root, "api"), _ => provider);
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
            var chat = window.CurrentChat;
            chat.Draft = "Pause for an in-flight correction";
            await window.SendAsync();
            await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await UntilAsync(() => chat.CanSteer && chat.Items.Count > 0, "Session did not start.");
            chat.Draft = "Only one page";
            await window.SteerAsync();
            Assert.Equal("Only one page", chat.Draft);
            provider.Finish.TrySetResult();
            await UntilAsync(() => !chat.Busy && !chat.Submitting, "Correction did not settle.");
            Assert.Null(chat.Warning);
            Assert.Empty(chat.Draft);
            Assert.Equal(4, chat.Items.Count);
            Assert.Single(chat.Items, m => m.Text == "Only one page");
            await window.OpenAsync(chat.Id!);
            Assert.Equal(4, window.CurrentChat.Items.Count);
            Assert.Empty(window.Host.Store.List());
            Assert.Single(remote.Store.Messages(chat.Id!), m => m.Content == "Only one page");
        }
        finally
        {
            provider.Finish.TrySetResult();
            await stop.CancelAsync();
            await server.WaitAsync(TimeSpan.FromSeconds(25), Token);
        }
    });
}
