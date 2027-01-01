using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.Views;
using Hermes.Gateway;
using Hermes.Runtime;

[assembly: AvaloniaTestApplication(typeof(Hermes.Desktop.Tests.TestApp))]

namespace Hermes.Desktop.Tests;

public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia().UseHarfBuzz()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public sealed partial class WindowTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class FixtureProvider : IChatProvider
    {
        public const string Reply = """
            ## Next steps

            The project uses **.NET 11** and Avalonia. Run these commands from the solution folder.

            ~~~sh
            dotnet build
            dotnet test
            ~~~

            - Review the test report.
            - Launch the desktop client.
            """;
        public TaskCompletionSource Streaming { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool SuggestMemory { get; set; }
        public string? RepeatProposal { get; set; }
        public bool FailNextRequest { get; set; }
        public bool IgnoreCancellation { get; set; }
        public TaskCompletionSource? FinishFollowing { get; set; }
        public bool WaitForGoalCheck { get; set; }
        public bool WaitForSide { get; set; }
        public bool WaitForBackground { get; set; }
        public TaskCompletionSource<string> BackgroundStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseBackground { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> SideStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SideCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SideCount { get; private set; }
        public ToolCall? NextAction { get; set; }
        public Func<IReadOnlyList<ChatMessage>, CancellationToken, Task>? ObserveInput { get; set; }
        public Dictionary<string, ToolCall> DelayedActions { get; } = [];

        public async Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools, Action<string> onText, Action<TokenUsage>? onUsage = null,
            CancellationToken cancellationToken = default)
        {
            if (ObserveInput != null) await ObserveInput(messages, cancellationToken);
            if (FailNextRequest)
            {
                FailNextRequest = false;
                throw new HttpRequestException("Temporary failure", null, System.Net.HttpStatusCode.ServiceUnavailable);
            }
            if (messages[0].Content.StartsWith("You are an independent read-only assistant.", StringComparison.Ordinal))
            {
                Assert.All(tools, tool => Assert.True(tool.Name is "read_file" or "search_files"));
                BackgroundStarted.TrySetResult(messages[^1].Content);
                if (WaitForBackground) await ReleaseBackground.Task.WaitAsync(cancellationToken);
                onUsage?.Invoke(new(15, 5));
                return new("assistant", "One finding about the startup test.");
            }
            if (messages[^1].Content.StartsWith("Conversation snapshot\n", StringComparison.Ordinal))
            {
                Assert.Empty(tools);
                SideCount++;
                SideStarted.TrySetResult(messages[^1].Content);
                if (WaitForSide)
                {
                    try { await Finish.Task.WaitAsync(cancellationToken); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        SideCancelled.TrySetResult();
                        throw;
                    }
                }
                onUsage?.Invoke(new(18, 12));
                return new("assistant", SideAnswer);
            }
            if (messages[0].Content.StartsWith("Evaluate the user's standing goal", StringComparison.Ordinal))
            {
                Assert.Empty(tools);
                if (WaitForGoalCheck)
                {
                    Streaming.TrySetResult();
                    await Finish.Task.WaitAsync(cancellationToken);
                }
                onUsage?.Invoke(new(10, 4));
                return new("assistant", """
                    {"verdict":"done","reason":"The tools and runtime were identified.","evidence":["The project uses **.NET 11** and Avalonia."]}
                    """);
            }
            if (NextAction is { } call)
            {
                NextAction = null;
                return new("assistant", "", [call]);
            }
            if (RepeatProposal is { } proposal)
            {
                Assert.Empty(tools);
                Assert.Equal(["system", "user"], messages.Select(m => m.Role));
                return new("assistant", proposal);
            }
            if (SuggestMemory)
            {
                Assert.Empty(tools);
                return new("assistant", """{"suggestions":[{"target":"user","content":"Prefers metric units."}]}""");
            }
            if (messages[^1].Content == "Write test note")
                return new("assistant", "", [new("edit", "write_file", """{"path":"note.md","content":"A local note"}""")]);
            if (messages[^1].Content == "Plan this release")
                return new("assistant", "", [new("plan", "todo_list", """
                    {"todos":[{"id":"build","content":"Build the solution","status":"completed"},
                    {"id":"test","content":"Run the test suite","status":"in_progress"},
                    {"id":"publish","content":"Publish the applications"}]}
                    """)]);
            if (messages[^1].Content.StartsWith("Pause", StringComparison.Ordinal))
            {
                onText("In progress");
                Streaming.TrySetResult();
                var finish = FinishFollowing != null && messages.Count(row => row.Role == "user") > 1 ? FinishFollowing : Finish;
                if (IgnoreCancellation) await finish.Task;
                else await finish.Task.WaitAsync(cancellationToken);
                if (DelayedActions.TryGetValue(messages[^1].Content, out var action)) return new("assistant", "", [action]);
                return new("assistant", "Finished");
            }
            onText(Reply[..4]);
            onText(Reply[4..]);
            onUsage?.Invoke(new(24, 16));
            return new("assistant", Reply);
        }
    }

    private static async Task UntilAsync(Func<bool> predicate, string reason)
    {
        var timeout = DateTime.UtcNow.AddSeconds(25);
        while (!predicate() && DateTime.UtcNow < timeout)
            await Task.Delay(20, Token);
        Assert.True(predicate(), reason);
    }

    private static Button ButtonNamed(Sheet dialog, string name, int index = 0)
    {
        dialog.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return dialog.GetVisualDescendants().OfType<Button>().Where(b =>
            b.Content as string == name && b.IsEffectivelyVisible).ElementAt(index);
    }

    private static async Task<Sheet> ChildEditorAsync(Sheet parent, string title)
    {
        bool Match(Sheet editor) => editor.IsVisible && editor.Title == title + " · Hermes";
        await UntilAsync(() => parent.OwnedWindows.OfType<Sheet>().Any(Match), "Missing child dialog " + title);
        return parent.OwnedWindows.OfType<Sheet>().Single(Match);
    }

    private static void Frame(Window window, string name)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        using var bitmap = window.CaptureRenderedFrame();
        Assert.NotNull(bitmap);
        Assert.True(bitmap.PixelSize.Width > 250);
        if (Environment.GetEnvironmentVariable("DESKTOP_TEST_ARTIFACTS") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            bitmap.Save(Path.Combine(directory, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
    }

    private static async Task WithWindowAsync(Func<MainWindow, FixtureProvider, Task> test,
        Action<AgentHost>? setup = null, DesktopLaunch? launch = null,
        Hermes.Portal.NousPortal? portal = null, IReportChannels? reports = null, Func<string, string?>? transferRead = null,
        Action<ProviderOptions>? observed = null)
    {
        var root = Directory.CreateTempSubdirectory("HermesDesktop-");
        var profile = new Profile(root.FullName);
        var provider = new FixtureProvider();
        var host = new AgentHost(profile, options => { observed?.Invoke(options); return provider; }, reports, portal)
        {
            TransferEnvironment = transferRead ?? Environment.GetEnvironmentVariable,
            TransferClock = transferRead == null ? TimeProvider.System : new TransferTime()
        };
        host.Configure(host.Settings with { Model = "local-model" });
        setup?.Invoke(host);
        App.SetAppearance(host.Settings.Theme);
        var window = new MainWindow(host, launch ?? new DesktopLaunch());
        try
        {
            window.Show();
            await UntilAsync(() => !string.IsNullOrEmpty(window.ChatCount.Text) || window.CurrentChat.HasWarning,
                "The main window did not finish loading.");
            Assert.Null(window.CurrentChat.Warning);
            await test(window, provider);
        }
        finally
        {
            provider.Finish.TrySetResult();
            window.Close();
            if (window.OwnedWindows.OfType<Sheet>().FirstOrDefault(s => s.Title == "Unsent drafts · Hermes") is { } drafts)
                Click(drafts.Accept);
            await UntilAsync(() => !window.IsVisible, "The window did not shut down.");
            root.Delete(true);
        }
    }

    [AvaloniaFact]
    public Task ComposerRendersAndSendsTextWithKeyboard() => WithWindowAsync(async (window, _) =>
    {
        var chat = window.CurrentChat;
        Frame(window, "welcome");
        Assert.True(chat.Empty);
        Assert.True(window.Chat.Greeting.IsEffectivelyVisible);
        Assert.False(window.Chat.SendButton.IsEnabled);
        window.Chat.Composer.Focus();
        window.KeyTextInput("How do I build this project?");
        Assert.Equal("How do I build this project?", chat.Draft);
        Assert.True(window.Chat.SendButton.IsEnabled);
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await UntilAsync(() => chat.HasWarning || chat.Id != null && !chat.Busy, "No reply arrived.");
        Assert.Null(chat.Warning);
        Assert.Equal("", chat.Draft);
        Assert.Equal(FixtureProvider.Reply, chat.Items.Last().Text);
        Assert.Equal(24, chat.InputTokens);
        Assert.Equal(16, chat.OutputTokens);
        Assert.Equal(2, window.Chat.Transcript.ItemCount);
        Assert.False(window.Chat.Greeting.IsEffectivelyVisible);
        Frame(window, "conversation");
        Assert.Contains(window.Chat.Transcript.GetVisualDescendants().OfType<MarkdownView>(),
            item => item.IsEffectivelyVisible && item.Markdown == FixtureProvider.Reply);
        await window.BranchAsync(chat.Items.First().Source, true);
        Assert.NotEqual(chat.Id, window.CurrentChat.Id);
        Assert.Equal("How do I build this project?", window.Chat.Composer.Text);
        Assert.True(window.CurrentChat.Empty);
        Assert.Equal(3, window.Host.Store.Messages(chat.Id!).Count);
    });

    [AvaloniaFact]
    public Task StreamingContinuesAcrossNavigationAndDraftSurvives() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "Pause while I switch chats";
        var sending = window.SendAsync();
        await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        await UntilAsync(() => chat.Items.LastOrDefault()?.Text == "In progress", "The partial reply did not render.");
        chat.Draft = "Next question";
        await window.FreshAsync();
        var next = window.CurrentChat;
        Assert.NotSame(chat, next);
        Assert.Empty(next.Items);
        next.Draft = "Different question";
        provider.Finish.TrySetResult();
        await sending;
        Assert.Same(next, window.CurrentChat);
        Assert.Equal("Different question", window.Chat.Composer.Text);
        await window.OpenAsync(chat.Id!);
        Assert.Equal("Next question", window.Chat.Composer.Text);
        Assert.Equal("Finished", window.CurrentChat.Items.Last().Text);
        await window.FreshAsync();
        Assert.Equal("Different question", window.CurrentChat.Draft);
    });

    [AvaloniaFact]
    public Task StopKeepsVisiblePartialReplyAndEndsTurn() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "Pause to cancel";
        var sending = window.SendAsync();
        await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        await window.StopAsync();
        await sending;
        Assert.False(chat.Busy);
        Assert.Equal("Stopped.", chat.Warning);
        Assert.True(chat.Items.Last().IsError);
        Assert.Equal("In progress", window.Host.Store.Messages(chat.Id!)[^1].Content);
        Assert.True(window.Chat.SendButton.IsEffectivelyVisible);
    });

    [AvaloniaFact]
    public Task SwitchingProfilesKeepsDraftAndHistorySeparate() => WithWindowAsync(async (window, _) =>
    {
        window.CurrentChat.Draft = "Private local draft";
        await window.SwitchProfileAsync("reviewer");
        Assert.Equal("reviewer", window.Host.Profile.Name);
        Assert.Empty(window.Chat.Composer.Text!);
        window.CurrentChat.Draft = "Different profile";
        await window.SwitchProfileAsync("default");
        Assert.Equal("Private local draft", window.Chat.Composer.Text);
        Assert.Empty(window.Host.Store.List());
    });

    [AvaloniaFact]
    public Task SettingsSwitchesRoutesAndClearsInheritedKeyVariable() => WithWindowAsync(async (window, _) =>
    {
        var showing = window.SettingsAsync();
        await UntilAsync(() => window.OwnedWindows.Count > 0, "Settings did not open.");
        var settings = Assert.Single(window.OwnedWindows.OfType<Sheet>());
        Frame(settings, "settings");
        var tabs = Assert.Single(settings.Form.Children.OfType<TabControl>());
        var fields = settings.GetVisualDescendants().OfType<TextBox>().ToList();
        var address = fields.Single(f => f.PlaceholderText == "Provider base URL");
        var variable = fields.Single(f => f.PlaceholderText == "Optional environment variable");
        var model = fields.Single(f => f.PlaceholderText == "Model ID");
        variable.Text = "MY_LOCAL_API_KEY";
        address.Text = "http://127.0.0.1:1234/v1";
        Assert.Empty(variable.Text!);
        model.Text = "new-model";
        tabs.SelectedIndex = 2;
        Frame(settings, "subagents");
        tabs.SelectedIndex = 3;
        Frame(settings, "connections");
        tabs.SelectedIndex = 4;
        Frame(settings, "voice");
        tabs.SelectedIndex = 5;
        Frame(settings, "tools");
        settings.Accept.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.True(await showing.WaitAsync(TimeSpan.FromSeconds(15), Token));
        Assert.Equal("new-model", window.CurrentChat.Model);
        Assert.Equal("http://127.0.0.1:1234/v1", window.Host.Profile.Load().BaseUrl);
    });

    [AvaloniaFact]
    public Task BoardDisplaysTasksAndOpensEditor() => WithWindowAsync(async (window, _) =>
    {
        var board = window.Host.Board;
        var first = board.Create("Review the build", assignee: "reviewer");
        board.Create("Prepare release notes", parents: [first.Id]);
        var running = board.Create("Test local startup", priority: 2);
        board.Transition(running.Id, "running");
        var open = window.BoardAsync();
        await UntilAsync(() => window.OwnedWindows.Count > 0, "Board did not open.");
        var sheet = Assert.Single(window.OwnedWindows.OfType<Sheet>());
        Frame(sheet, "board");
        var labels = sheet.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text);
        Assert.Contains("Review the build", labels);
        Assert.Contains("Prepare release notes", labels);
        var create = sheet.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "New task");
        create.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => sheet.OwnedWindows.Count > 0, "Task editor did not open.");
        var editor = Assert.Single(sheet.OwnedWindows.OfType<Sheet>());
        Frame(editor, "board-editor");
        editor.GetVisualDescendants().OfType<TextBox>().Single(b => b.PlaceholderText == "Task title").Text = "Check CLI help";
        editor.Accept.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => board.List().Count == 4, "The new card was not created.");
        sheet.Close();
        await open;
    });

    [AvaloniaFact]
    public Task LightThemeAndNarrowWindowKeepControlsUsable() => WithWindowAsync((window, _) =>
    {
        window.Width = 680;
        window.Height = 520;
        Frame(window, "light-narrow");
        Assert.False(window.Sidebar.IsVisible);
        Assert.True(window.Chat.Composer.Bounds.Width > 200);
        Assert.True(window.Chat.SendButton.TranslatePoint(new Point(), window)!.Value.Y < window.Bounds.Height - 30);
        return Task.CompletedTask;
    }, host => host.Configure(host.Settings with { Theme = Appearance.Light }));

    [AvaloniaFact]
    public Task LongHistoryIsVirtualizedAndRestoresDraft() => WithWindowAsync(async (window, _) =>
    {
        Frame(window, "long");
        var chat = window.CurrentChat;
        Assert.Equal(2000, window.Host.Store.Get(chat.Id!)!.MessageCount);
        Assert.Equal(80, window.Chat.Transcript.ItemCount);
        Assert.Equal("Message number 2000", chat.Items[^1].Text);
        Assert.True(window.Chat.Earlier.IsEffectivelyVisible);
        await window.ReadHistoryAsync(chat);
        Assert.Equal(160, window.Chat.Transcript.ItemCount);
        Assert.Equal("Message number 1841", chat.Items[0].Text);
        Assert.Equal("Continue later", window.Chat.Composer.Text);
        Assert.InRange(window.Chat.Transcript.GetVisualDescendants().OfType<ListBoxItem>().Count(), 1, 100);
    }, host =>
    {
        var chat = host.CreateChat("Long session");
        host.Store.AppendBatch(chat.Id, Enumerable.Range(1, 2000)
            .Select(i => new ChatMessage(i % 2 == 0 ? "assistant" : "user", $"Message number {i}")).ToArray());
        host.Store.SaveDraft(chat.Id, "Continue later");
        host.Configure(host.Settings with { LastSession = chat.Id });
    });

    public static bool HasOracle => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TEST_HERMES_EXECUTABLE"));
    public static bool HasGroupOracle => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TEST_GROUP_EXECUTABLE"));

    [AvaloniaFact(Skip = "Requires a two-profile gateway with local fixture providers.", SkipUnless = nameof(HasGroupOracle))]
    public Task GroupRoomKeepsItsOwnTranscriptAndDraft() => WithWindowAsync(async (window, _) =>
    {
        var client = new GatewayClient();
        await client.ConnectLocalAsync(Environment.GetEnvironmentVariable("TEST_GROUP_EXECUTABLE")!, cancellationToken: Token);
        await window.UseGatewayAsync(client);
        var caps = await client.GroupCapabilitiesAsync(Token);
        var room = await client.CreateGroupAsync("Discussion", caps.Profiles.Take(2).ToArray(), cancellationToken: Token);
        try
        {
            await window.OpenGroupAsync(room.Id);
            var chat = window.CurrentChat;
            Assert.True(chat.IsGroup);
            Assert.True(chat.CanPost);
            chat.Draft = $"@{room.Members[0].Handle} please respond";
            await window.SendAsync();
            await UntilAsync(() => chat.Items.Count >= 2 && !chat.Busy, "No reply arrived from the group.");
            Assert.Equal(2, chat.Items.Count);
            Assert.Contains("answered successfully", chat.Items.Last().Text);
            Assert.True(chat.Items.Last().HasAuthor);
            Assert.All(chat.Items, item => Assert.False(item.CanBranch));
            Frame(window, "group");
            chat.Draft = "For the group";
            await window.FreshAsync();
            Assert.False(window.CurrentChat.IsGroup);
            Assert.Empty(window.Chat.Composer.Text!);
            await window.OpenGroupAsync(room.Id);
            Assert.Equal("For the group", window.Chat.Composer.Text);
            Assert.Equal(2, window.CurrentChat.Items.Count);
        }
        finally { await client.DisbandGroupAsync(room.Id, Token); }
    });

    [AvaloniaFact(Skip = "Requires an isolated upstream gateway with a local fixture provider.", SkipUnless = nameof(HasOracle))]
    public Task UpstreamGatewayRendersCanonicalTranscript() => WithWindowAsync(async (window, _) =>
    {
        var client = new GatewayClient();
        await client.ConnectLocalAsync(Environment.GetEnvironmentVariable("TEST_HERMES_EXECUTABLE")!, cancellationToken: Token);
        await window.UseGatewayAsync(client);
        var chat = window.CurrentChat;
        chat.Draft = "Desktop integration " + Guid.NewGuid().ToString("N");
        await window.SendAsync();
        await UntilAsync(() => chat.HasWarning || !chat.Busy && chat.Items.LastOrDefault()?.Source.Sequence > 0,
            "The gateway did not finish its turn.");
        Assert.Null(chat.Warning);
        Assert.Equal("Gateway answered successfully.", chat.Items.Last().Text.Trim());
        Assert.Equal(2, window.Chat.Transcript.ItemCount);
        Frame(window, "gateway");
        var report = window.ContextWindowAsync();
        var context = await ModalAsync(window);
        Frame(context, "context-upstream");
        Assert.Contains(context.Form.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("GATEWAY") == true);
        Assert.DoesNotContain(context.Form.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("Desktop integration") == true);
        Click(context.Cancel);
        await report;
        await window.FreshAsync();
        await window.OpenAsync(chat.Id!);
        Assert.Equal(2, window.CurrentChat.Items.Count);
        Assert.Empty(window.Host.Store.List());
        await client.ArchiveAsync(chat.Id!, true, Token);
    });
}
