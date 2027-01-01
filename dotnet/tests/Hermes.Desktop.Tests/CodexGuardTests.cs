using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Codex;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task CodexRefusesIndirectCommandsMalformedLaunchAndChangedReviews() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            EnableCodexFixture(window);
            foreach (var verb in new[] { "/codex login", "/codex\nnew", "/codex" })
            {
                chat.Draft = verb;
                chat.PastedInput = verb == "/codex";
                await window.SendAsync();
                Assert.Empty(window.OwnedWindows);
                Assert.Equal(verb, chat.Draft);
                Assert.True(chat.HasWarning);
            }
            chat.Draft = "";
            chat.Draft = "/codex";
            var opening = window.SendAsync();
            var sheet = await ModalAsync(window);
            var path = SetupInput(sheet, "Absolute executable path");
            var model = SetupInput(sheet, "Model ID");
            path.Text = "codex";
            model.Text = CodexModel;
            Click(ButtonNamed(sheet, "Start Codex chat"));
            Assert.Contains("full local path", sheet.Error.Text);
            path.Text = CodexBinary;
            foreach (string value in new[] { "", "bad value", "--login", "sk-fake", new string('a', 129) })
            {
                model.Text = value;
                Click(ButtonNamed(sheet, "Start Codex chat"));
                Assert.Contains("model ID", sheet.Error.Text);
                Assert.Empty(sheet.OwnedWindows);
            }
            model.Text = CodexModel;
            window.Host.Pause.Engage("fixture");
            Click(ButtonNamed(sheet, "Start Codex chat"));
            Assert.Contains("Resume new work", sheet.Error.Text);
            Click(ButtonNamed(sheet, "Sign in"));
            Assert.Contains("Resume new work", sheet.Error.Text);
            window.Host.Pause.Resume();
            var start = ButtonNamed(sheet, "Start Codex chat");
            Click(start);
            var review = await ChildEditorAsync(sheet, CodexReviewTitle);
            model.Text = "changed";
            Click(review.Accept);
            await UntilAsync(() => start.IsEffectivelyVisible, "A stale review was not retired.");
            Assert.Empty(window.Host.Store.List());
            Click(sheet.Cancel);
            await opening;
            Assert.Empty(chat.Draft);
            Assert.False(provider.Streaming.Task.IsCompleted);
        });

    [AvaloniaFact]
    public Task CodexRejectsAttachmentsFilesCommandsLiveInputAndQueuedControls() =>
        WithWindowAsync(async (window, provider) =>
        {
            var thread = await OpenCodexFixtureAsync(window);
            var chat = window.CurrentChat;
            Assert.False(window.Chat.QueueButton.IsEffectivelyVisible);
            Assert.False(window.Chat.SteerButton.IsEffectivelyVisible);
            Assert.False(window.Chat.ProjectButton.IsEffectivelyVisible);
            foreach (var text in new[] { "/skills", "/live share", "/codex extra", "/queue anything", "@file:notes.md",
                "Look at @folder:reports", "hermes-live:" + new string('a', 43), new string('λ', 65537) })
            {
                chat.Draft = text;
                await window.SendAsync();
                Assert.True(chat.HasWarning);
                Assert.True(text == chat.Draft);
                Assert.Empty(thread.Sent);
                Assert.Empty(window.OwnedWindows);
            }
            chat.Draft = "direct text";
            chat.Files.Add(new("local.txt", "text/plain", "eA=="));
            await window.SendAsync();
            await window.QueueLocalDraftAsync(chat);
            Assert.Empty(window.Host.Store.QueuedInputs(thread.SessionId));
            Assert.Equal("direct text", chat.Draft);
            Assert.Single(chat.Files);
            Assert.Empty(thread.Sent);
            chat.Files.Clear();
            window.Host.Pause.Engage("fixture");
            await window.SendAsync();
            Assert.Equal("direct text", chat.Draft);
            Assert.Empty(thread.Sent);
            window.Host.Pause.Resume();
            await window.SendAsync();
            Assert.Equal("direct text", Assert.Single(thread.Sent));
            Assert.False(chat.Items.Last().CanSpeak);
            Assert.False(chat.Items.Last().CanBranch);
            Assert.False(provider.Streaming.Task.IsCompleted);
        });

    [AvaloniaFact]
    public Task CodexStopRetiresTheBusyThreadAndPreservesConcurrentTyping() =>
        WithWindowAsync(async (window, provider) =>
        {
            var thread = await OpenCodexFixtureAsync(window);
            thread.WaitForStop = true;
            var chat = window.CurrentChat;
            chat.Draft = "Question with a slow answer";
            var send = window.SendAsync();
            await thread.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.True(chat.Busy);
            Assert.False(chat.CanSteer);
            Assert.Null(chat.BusyInput);
            chat.Draft = "A later unsent thought";
            await window.SteerAsync();
            await window.SendAsync();
            await window.QueueLocalDraftAsync(chat);
            await window.StopAsync();
            await send;
            Assert.Equal(1, thread.Disposals);
            Assert.Single(thread.Sent);
            Assert.Null(chat.Codex);
            Assert.False(chat.Busy);
            Assert.Equal("A later unsent thought", chat.Draft);
            Assert.Empty(window.Host.Store.QueuedInputs(thread.SessionId));
            Assert.Single(window.Host.Store.Messages(thread.SessionId));
            Assert.False(provider.Streaming.Task.IsCompleted);
        });

    [AvaloniaFact]
    public Task CodexExitInAnotherTabAndFailedSendsNeverFallbackOrEchoExceptions() =>
        WithWindowAsync(async (window, provider) =>
        {
            var first = await OpenCodexFixtureAsync(window);
            first.Fail = true;
            var failed = window.CurrentChat;
            failed.Draft = "First";
            await window.SendAsync();
            Assert.Equal(1, first.Disposals);
            Assert.True(failed.NeedsProviderReview);
            Assert.Single(first.Sent);
            Assert.DoesNotContain(CodexFixtureFault, failed.Warning);
            Assert.Single(window.Host.Store.Messages(first.SessionId));
            await window.FreshAsync();
            var second = await OpenCodexFixtureAsync(window);
            window.CurrentChat.Draft = "Second";
            await window.SendAsync();
            await window.FreshAsync();
            window.CurrentChat.Draft = "Unrelated draft";
            second.Disconnect();
            await UntilAsync(() => !window.CodexIndicator.IsVisible, "The dead owner was left attached.");
            Assert.Equal(1, second.Disposals);
            Assert.Equal("Unrelated draft", window.CurrentChat.Draft);
            await window.OpenAsync(second.SessionId);
            Assert.True(window.CurrentChat.NeedsProviderReview);
            Assert.Null(window.CurrentChat.Codex);
            Assert.False(provider.Streaming.Task.IsCompleted);
        });

    [AvaloniaFact]
    public Task CodexTabClosureRespectsAnExternalDraftUntilExplicitlyResolved() =>
        WithWindowAsync(async (window, _) =>
        {
            var thread = await OpenCodexFixtureAsync(window);
            var chat = window.CurrentChat;
            window.Host.Store.SaveDraft(thread.SessionId, "A newer note");
            chat.Draft = "My note";
            var closing = window.CloseCurrentTabAsync();
            Click((await ModalAsync(window)).Accept);
            await Assert.ThrowsAsync<InvalidOperationException>(() => closing);
            Assert.True(thread.IsRunning);
            Assert.True(chat.DraftConflict);
            Assert.Equal("My note", chat.Draft);
            Assert.Equal("A newer note", window.Host.Store.Get(thread.SessionId)?.Draft);
            var resolve = window.CompareDraftsAsync(chat);
            Click((await ModalAsync(window)).Accept);
            await resolve;
            Assert.False(chat.DraftConflict);
            closing = window.CloseCurrentTabAsync();
            Click((await ModalAsync(window)).Accept);
            await closing;
            Assert.Equal(1, thread.Disposals);
            Assert.Equal("My note", window.Host.Store.Get(thread.SessionId)?.Draft);
            Assert.Empty(thread.Sent);
        });

    [AvaloniaFact]
    public Task CodexSettingsSuccessForgetsDeviceCodeAndKeepsProviderAndDraft() =>
        WithWindowAsync(async (window, provider) =>
        {
            var original = window.Host.Settings;
            window.CurrentChat.Draft = "Ordinary provider draft";
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.CodexAccount = async (_, action, approval, display, token) =>
            {
                if (!await approval(CodexReview(action), token)) return null;
                await display!(new("https://auth.openai.com/codex/device", "ABCD-1234"), token);
                ready.TrySetResult();
                await finish.Task.WaitAsync(token);
                return new CodexStatus(true);
            };
            var opening = window.SettingsAsync();
            var settings = await ModalAsync(window);
            var model = settings.GetVisualDescendants().OfType<TextBox>().First(field => field.Text == original.Model);
            model.Text = "unsaved-model";
            Click(ButtonNamed(settings, "Codex account and chat"));
            var sheet = await ModalAsync(window);
            SetupInput(sheet, "Absolute executable path").Text = CodexBinary;
            Click(ButtonNamed(sheet, "Sign in"));
            Click((await ChildEditorAsync(sheet, CodexReviewTitle)).Accept);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            var label = sheet.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == "ABCD-1234");
            finish.TrySetResult();
            await UntilAsync(() => string.IsNullOrEmpty(label.Text), "A completed sign-in left the device challenge visible.");
            Click(sheet.Cancel);
            Assert.False(await opening);
            Assert.Equal(original, window.Host.Settings);
            Assert.Equal("Ordinary provider draft", window.CurrentChat.Draft);
            Assert.Empty(window.Host.Store.List());
            Assert.False(provider.Streaming.Task.IsCompleted);
        });

    [AvaloniaFact]
    public Task CodexInvalidOrExpiredDeviceChallengesNeverReachTheOperatorOrHistory() =>
        WithWindowAsync(async (window, provider) =>
        {
            var opening = window.ManageCodexAsync();
            var sheet = await ModalAsync(window);
            SetupInput(sheet, "Absolute executable path").Text = CodexBinary;
            Func<CodexDeviceCode, CancellationToken, Task>? late = null;
            window.CodexAccount = async (_, action, approval, display, token) =>
            {
                if (!await approval(CodexReview(action), token)) return null;
                late = display;
                await display!(new("https://invalid.example", CodexFixtureFault), token);
                return new CodexStatus(true);
            };
            Click(ButtonNamed(sheet, "Sign in"));
            var review = await ChildEditorAsync(sheet, CodexReviewTitle);
            Click(review.Accept);
            await UntilAsync(() => sheet.Error.IsVisible, "Malformed challenge was accepted.");
            Assert.DoesNotContain(sheet.GetVisualDescendants().OfType<TextBlock>(), block =>
                block.Text?.Contains("invalid.example", StringComparison.Ordinal) == true ||
                block.Text?.Contains(CodexFixtureFault, StringComparison.Ordinal) == true);
            Assert.NotNull(late);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                late(new("https://auth.openai.com/codex/device", "ABCD-1234"), Token));
            Click(sheet.Cancel);
            await opening;
            Assert.Empty(window.Host.Store.List());
            Assert.Empty(window.CurrentChat.Draft);
            Assert.False(provider.Streaming.Task.IsCompleted);
        });
}
