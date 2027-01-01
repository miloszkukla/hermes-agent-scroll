using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Codex;
using Hermes.Core;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static readonly string CodexBinary = Path.GetFullPath("fixture-codex", OperatingSystem.IsWindows() ? @"C:\opt" : "/opt");
    private const string CodexModel = "fixture-chat-1";
    private const string CodexReviewTitle = "Review Codex access";
    private const string CodexFixtureFault = "private fixture error";

    private sealed class TestCodex : ICodexChat
    {
        private readonly AgentHost _host;
        private readonly FileStream _claim;
        private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string SessionId { get; }
        public string Model => CodexModel;
        public Task Completion => _end.Task;
        public bool IsRunning => !Completion.IsCompleted;
        public int Disposals { get; private set; }
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool WaitForStop { get; set; }
        internal bool Fail { get; set; }
        internal List<string> Sent { get; } = [];
        internal TurnCallbacks? Observed { get; private set; }

        internal TestCodex(AgentHost host)
        {
            _host = host;
            // Deliberately separate from the configured provider. An unbound transcript
            // with committed text also requires explicit provider review on normal sends.
            SessionId = host.Store.Create("Codex", model: Model).Id;
            _claim = host.ClaimSelected(SessionId);
        }

        public async Task<ChatMessage> SendAsync(string text, TurnCallbacks? callbacks = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Sent.Add(text);
            Observed = callbacks;
            callbacks?.Committed?.Invoke(_host.Store.Append(SessionId, new("user", text)));
            Started.TrySetResult();
            if (WaitForStop) await Task.Delay(Timeout.Infinite, token);
            if (Fail) throw new IOException(CodexFixtureFault);
            const string answer = "A lunar eclipse happens when Earth moves between the Sun and the Moon.";
            callbacks?.Delta?.Invoke(answer);
            callbacks?.Usage?.Invoke(new(24, 16));
            var reply = _host.Store.Append(SessionId, new("assistant", answer));
            _host.Store.AddUsage(SessionId, 24, 16);
            callbacks?.Committed?.Invoke(reply);
            return reply;
        }

        internal void Disconnect() => _end.TrySetException(new IOException(CodexFixtureFault));

        public ValueTask DisposeAsync()
        {
            Disposals++;
            _claim.Dispose();
            _end.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private static ApprovalRequest CodexReview(CodexOperation action) => new("codex_start",
        "Start an isolated Codex app-server for this operation?",
        $"Operation   {action}\nProfile   demo\n" + (action == CodexOperation.Chat ? $"Model   {CodexModel}\n" : "") +
        $"Executable   {CodexBinary}\nSHA-256   {new string('a', 64)}\nPrivate state   /profiles/demo/codex\n\n" +
        "This executable can use your account and the network. Only approve a trusted binary.");

    private static void EnableCodexFixture(MainWindow window)
    {
        window.StartCodexChat = async (path, model, approval, token) =>
        {
            if (path != CodexBinary || model != CodexModel) throw new InvalidOperationException();
            return await approval(CodexReview(CodexOperation.Chat), token) ? new TestCodex(window.Host) : null;
        };
    }

    private static async Task<TestCodex> OpenCodexFixtureAsync(MainWindow window, bool capture = false)
    {
        EnableCodexFixture(window);
        var opening = window.ManageCodexAsync();
        var sheet = await ModalAsync(window);
        SetupInput(sheet, "Absolute executable path").Text = CodexBinary;
        SetupInput(sheet, "Model ID").Text = CodexModel;
        if (capture) Frame(sheet, "codex-setup");
        Click(ButtonNamed(sheet, "Start Codex chat"));
        var review = await ChildEditorAsync(sheet, CodexReviewTitle);
        if (capture) Frame(review, "codex-review");
        Click(review.Accept);
        await opening.WaitAsync(TimeSpan.FromSeconds(10), Token);
        return Assert.IsType<TestCodex>(window.CurrentChat.Codex);
    }

    [AvaloniaFact]
    public Task CodexFreshThreadIsTextOnlyAcrossTabsAndNeedsReviewOnRetirement() =>
        WithWindowAsync(async (window, provider) =>
        {
            var original = window.Host.Settings;
            var home = window.CurrentChat;
            home.Draft = "Keep this ordinary draft.";
            var attachment = new ChatAttachment("private.md", "text/plain", "eA==");
            home.Files.Add(attachment);
            var active = await OpenCodexFixtureAsync(window, true);
            var chat = window.CurrentChat;
            Assert.True(window.Host.ChatInUse(active.SessionId));
            await window.ObservePanesAsync();
            Assert.True(chat.CanPost);
            Assert.False(chat.WorkingElsewhere);
            Assert.False(chat.ShowComposerTools);
            Assert.False(window.Chat.PermissionsButton.IsEffectivelyVisible);
            Assert.False(window.Chat.ProjectButton.IsEffectivelyVisible);
            Assert.Equal(original.Model, window.Host.Settings.Model);
            Assert.Equal(original.BaseUrl, window.Host.Settings.BaseUrl);
            Assert.Empty(chat.Files);
            Assert.Empty(chat.Items);
            Assert.Empty(chat.Draft);
            chat.Draft = "What causes a lunar eclipse?";
            await window.SendAsync();
            Assert.Equal(new[] { "What causes a lunar eclipse?" }, active.Sent);
            Assert.Equal(2, chat.Items.Count);
            Assert.Equal(24, chat.InputTokens);
            Assert.Equal(16, chat.OutputTokens);
            Assert.Empty(chat.Draft);
            var callbacks = Assert.IsType<TurnCallbacks>(active.Observed);
            Assert.Null(callbacks.Approve);
            Assert.Null(callbacks.Ask);
            Assert.Null(callbacks.Steering);
            Assert.Null(callbacks.Personality);
            Assert.Null(callbacks.WorkspaceInput);
            Assert.Null(callbacks.LiveReply);
            Assert.Null(callbacks.Fast);
            Assert.Null(callbacks.Reasoning);
            Assert.Null(callbacks.Desktop);
            Assert.Null(callbacks.Reply);
            Assert.False(callbacks.OfferFallbacks);
            Assert.False(callbacks.AllowDelegation);
            Assert.False(chat.Items[0].CanEdit);
            Assert.False(chat.Items[0].CanReply);
            chat.Draft = "How often does that happen?";
            Frame(window, "codex-chat");
            await window.FreshAsync();
            Assert.True(window.CodexIndicator.IsVisible);
            Assert.Same(home, window.CurrentChat);
            Assert.Equal("Keep this ordinary draft.", home.Draft);
            Assert.Same(attachment, Assert.Single(home.Files));
            Assert.True(active.IsRunning);
            await window.ManageCodexAsync();
            Assert.Same(active, window.CurrentChat.Codex);
            Assert.Equal("How often does that happen?", window.CurrentChat.Draft);
            Assert.False(window.CodexIndicator.IsVisible);
            var close = window.CloseCurrentTabAsync();
            Click((await ModalAsync(window)).Cancel);
            await close;
            Assert.Same(active, window.CurrentChat.Codex);
            close = window.CloseCurrentTabAsync();
            Click((await ModalAsync(window)).Accept);
            await close;
            Assert.Equal(1, active.Disposals);
            Assert.False(window.Host.ChatInUse(active.SessionId));
            await window.OpenAsync(active.SessionId);
            Assert.Null(window.CurrentChat.Codex);
            Assert.Equal("How often does that happen?", window.CurrentChat.Draft);
            Assert.True(window.CurrentChat.NeedsProviderReview);
            var send = window.SendAsync();
            var review = await ModalAsync(window);
            Assert.Equal("Review provider · Hermes", review.Title);
            Click(review.Cancel);
            await send;
            Assert.Single(active.Sent);
            Assert.False(provider.Streaming.Task.IsCompleted);
            home.Files.Clear();
        });

    [AvaloniaFact]
    public Task CodexSetupAvailableWithoutProviderAndDeclinePreservesDraftAtMinimumSize() =>
        WithWindowAsync(async (window, provider) =>
        {
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            window.UpdateLayout();
            EnableCodexFixture(window);
            var source = window.CurrentChat;
            source.Draft = "Keep my first question.";
            var opening = window.ChooseModelAsync();
            var fromSetup = await ModalAsync(window);
            Click(ButtonNamed(fromSetup, "Codex account and chat"));
            var setup = await ModalAsync(window);
            Assert.Equal("Codex account and chat · Hermes", setup.Title);
            SetupInput(setup, "Absolute executable path").Text = CodexBinary;
            SetupInput(setup, "Model ID").Text = CodexModel;
            Frame(setup, "codex-setup-compact");
            var launch = ButtonNamed(setup, "Start Codex chat");
            launch.BringIntoView();
            setup.UpdateLayout();
            Assert.True(launch.IsEffectivelyVisible);
            Click(launch);
            var review = await ChildEditorAsync(setup, CodexReviewTitle);
            Frame(review, "codex-review-compact");
            Assert.True(review.Cancel.IsEffectivelyVisible);
            Assert.True(review.Accept.IsEffectivelyVisible);
            Click(review.Cancel);
            await UntilAsync(() => launch.IsEffectivelyVisible, "Declining the review did not restore setup.");
            Click(setup.Cancel);
            await opening;
            Assert.Same(source, window.CurrentChat);
            Assert.Equal("Keep my first question.", source.Draft);
            Assert.Empty(window.Host.Settings.Model);
            Assert.Empty(window.Host.Store.List());
            Assert.False(provider.Streaming.Task.IsCompleted);
            var thread = await OpenCodexFixtureAsync(window);
            Frame(window, "codex-chat-compact");
            var end = window.StopCodexAsync(thread);
            Click((await ModalAsync(window)).Accept);
            Assert.True(await end);
        }, host => host.Configure(host.Settings with { Model = "" }));

    [AvaloniaFact]
    public Task CodexAccountUsesSeparateCancelableReviewsAndWipesTheChallenge() =>
        WithWindowAsync(async (window, provider) =>
        {
            var source = window.CurrentChat;
            var statuses = new List<CodexOperation>();
            var displayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.CodexAccount = async (path, action, approval, display, token) =>
            {
                if (path != CodexBinary || !await approval(CodexReview(action), token)) return null;
                statuses.Add(action);
                if (action == CodexOperation.Login)
                {
                    if (display == null) throw new InvalidOperationException();
                    await display(new("https://auth.openai.com/codex/device", "ABCD-1234"), token);
                    displayed.TrySetResult();
                    try { await Task.Delay(Timeout.Infinite, token); }
                    finally { cancelled.TrySetResult(); }
                }
                return new CodexStatus(action == CodexOperation.Status);
            };
            source.Draft = "/codex";
            var opening = window.SendAsync();
            var sheet = await ModalAsync(window);
            SetupInput(sheet, "Absolute executable path").Text = CodexBinary;
            bool Shows(string text) => sheet.GetVisualDescendants().OfType<TextBlock>()
                .Any(block => block.IsEffectivelyVisible && block.Text?.Contains(text, StringComparison.Ordinal) == true);
            async Task Review(string title)
            {
                Click(ButtonNamed(sheet, title));
                var review = await ChildEditorAsync(sheet, CodexReviewTitle);
                Assert.Equal(title, review.Accept.Content);
                Click(review.Accept);
            }
            await Review("Check status");
            await UntilAsync(() => Shows("Signed in to Codex"), "Account status was not updated.");
            await Review("Sign out");
            await UntilAsync(() => Shows("Signed out of Codex"), "Sign-out was not reflected.");
            await Review("Sign in");
            await displayed.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.True(Shows("Waiting for sign-in"));
            var label = sheet.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == "ABCD-1234");
            Click(sheet.Cancel);
            await opening;
            Assert.True(cancelled.Task.IsCompleted);
            Assert.True(string.IsNullOrEmpty(label.Text));
            Assert.Equal(new[] { CodexOperation.Status, CodexOperation.Logout, CodexOperation.Login }, statuses);
            Assert.Same(source, window.CurrentChat);
            Assert.Empty(window.Host.Store.List());
            Assert.False(provider.Streaming.Task.IsCompleted);
        });
}
