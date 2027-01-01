using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Codex;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    // Tests substitute a single window's two operations. Actual launches always go through AgentHost.
    internal delegate Task<CodexStatus?> AccountAction(string path, CodexOperation operation, ApprovalHandler approval,
        Func<CodexDeviceCode, CancellationToken, Task>? display, CancellationToken token);
    internal delegate Task<ICodexChat?> ChatAction(string path, string model, ApprovalHandler approval, CancellationToken token);
    internal AccountAction? CodexAccount { get; set; }
    internal ChatAction? StartCodexChat { get; set; }

    private bool _openingCodex;
    private string CodexAction => _ownedCodex == null ? "Codex account and chat" :
        _current.Codex == _ownedCodex ? "End Codex chat" : "Return to Codex chat";
    private void ReturnToCodex(object? sender, RoutedEventArgs e) => Run(ManageCodexAsync);

    private async Task CodexCommandAsync(ChatViewModel chat, string text)
    {
        if (chat != _current || !text.Trim().Equals("/codex", StringComparison.OrdinalIgnoreCase) ||
            chat.PastedInput || chat.BusyDraft || chat.Submitting || chat.Busy || chat.BrowsingInput ||
            chat.DraftConflict || chat.Remote || chat.IsGroup || chat.ApiManaged || _gateway != null)
        {
            chat.Warning = "Type /codex on its own in an idle private chat.";
            return;
        }
        if (chat.Draft.Trim() == text.Trim()) await RestoreCommandDraftAsync(chat, "/codex");
        if (chat == _current) await ManageCodexAsync();
    }

    internal async Task ManageCodexAsync()
    {
        if (_openingCodex || _closing || _checkingClose || _retiringCodex != null) return;
        var host = _host;
        var source = _current;
        if (_gateway != null || source.Remote || source.ApiManaged || source.IsGroup)
        {
            source.Warning = "Open a private chat on this device to use Codex.";
            return;
        }
        if (_ownedCodex is { } existing)
        {
            if (source.Codex == existing) await StopCodexAsync(existing);
            else await OpenAsync(existing.SessionId);
            return;
        }

        bool Current() => CanManageProfile(source, host) && !source.Submitting && !source.BrowsingInput &&
            !source.DraftConflict && !source.HasBrowser && _live == null && !_settingsOpen;
        if (!Current() || _questions.CurrentCount == 0)
        {
            source.Warning = "Start Codex from an idle private chat with no live viewer or browser.";
            return;
        }

        _openingCodex = true;
        try
        {
            await SaveDraftAsync(source);
            var active = await OnDispatcherAsync(() => SelectCodexAsync(host, Current), _lifetime.Token);
            if (active == null) return;
            if (!Current() || !active.IsRunning || active.Completion.IsCompleted)
            {
                await active.DisposeAsync();
                source.Warning = "Codex stopped before its chat opened.";
                return;
            }
            _ownedCodex = active;
            try
            {
                await OpenAsync(active.SessionId);
                if (_current.Codex != active || _current.ApiManaged || _current.Archived || _current.Workspace != null)
                    throw new InvalidOperationException();
                RefreshHeader();
                Run(() => WatchCodexAsync(active, _lifetime.Token));
            }
            catch
            {
                await ReleaseCodexAsync(active, true);
                throw;
            }
        }
        catch (Exception)
        {
            if (!_closing) source.Warning = "Couldn’t open Codex. Check the saved draft and start again from this device.";
        }
        finally { _openingCodex = false; }
    }

    private async Task<ICodexChat?> SelectCodexAsync(AgentHost host, Func<bool> current)
    {
        if (!current()) return null;
        var sheet = new Sheet("Codex account and chat", null, 640, 510);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = lifetime.Token;
        var path = Ui.Input(null, "Absolute executable path");
        var model = Ui.Input(null, "Model ID");
        ICodexChat? result = null;
        Task? work = null;
        bool busy = false;
        bool displaying = false;
        var status = Ui.Label("This profile has its own ChatGPT sign-in.", "muted");
        var browse = Ui.Button("Browse…", Browse, "outline");
        var notice = Ui.Label("", "muted");
        var address = ModelDetails("");
        var code = Ui.Label("", "display");
        var challenge = new StackPanel
        {
            Spacing = 12, IsVisible = false,
            Children =
            {
                Ui.Label("Sign in on a trusted device", "section"),
                Ui.Label("Open this address yourself and enter the code below. Keep the code private."),
                address, code, Ui.Label("Waiting for sign-in. Cancel to stop waiting and hide the code.", "muted")
            }
        };
        var controls = new StackPanel { Spacing = 10 };
        var launch = new Button { Content = "Start Codex chat", Classes = { "primary" } };
        launch.Click += (_, _) => Begin(CodexOperation.Chat);
        var actions = new WrapPanel();
        foreach (var (title, action) in new[] { ("Check status", CodexOperation.Status), ("Sign in", CodexOperation.Login), ("Sign out", CodexOperation.Logout) })
        {
            var button = Ui.Button(title, (_, _) => Begin(action), "outline");
            button.Margin = new Thickness(0, 0, 8, 0);
            actions.Children.Add(button);
        }
        controls.Children.Add(Ui.Label("Start a separate text chat. Your current model and drafts stay unchanged."));
        controls.Children.Add(Ui.Field("Codex executable", Ui.Columns(path, browse, "*,Auto"),
            "Linux only. Review the path and SHA-256 of a trusted binary before each action."));
        controls.Children.Add(Ui.Field("Account", Ui.Columns(actions, status, "Auto,*")));
        controls.Children.Add(Ui.Field("Model ID", model, "No tools, files or earlier messages. Your ChatGPT plan limits apply."));
        sheet.Actions.Children.Add(launch);
        sheet.Form.Children.Add(controls);
        sheet.Form.Children.Add(challenge);
        sheet.Form.Children.Add(notice);

        void HideChallenge()
        {
            displaying = false;
            address.Text = code.Text = "";
            challenge.IsVisible = false;
        }
        sheet.Closed += (_, _) => { HideChallenge(); lifetime.Cancel(); };
        path.TextChanged += (_, _) => { status.Text = "This profile has its own ChatGPT sign-in."; };
        try
        {
            await sheet.OpenAsync(this, path, token);
        }
        finally
        {
            HideChallenge();
            await lifetime.CancelAsync();
            if (work != null) await work;
            path.Text = model.Text = "";
        }
        return result;

        async void Browse(object? sender, RoutedEventArgs e)
        {
            try
            {
                var files = await sheet.StorageProvider.OpenFilePickerAsync(new() { Title = "Choose the Codex executable" });
                if (sheet.IsVisible && !busy && files.Count == 1 && files[0].TryGetLocalPath() is { } selected)
                    path.Text = selected;
            }
            catch (Exception) { if (sheet.IsVisible) status.Text = "Enter the full path to a local executable."; }
        }

        void Begin(CodexOperation action)
        {
            if (busy || !current() || !sheet.IsVisible || token.IsCancellationRequested) return;
            string executable = path.Text ?? "";
            string requested = model.Text ?? "";
            if (!Path.IsPathFullyQualified(executable) || executable != executable.Trim() || executable.Any(char.IsControl) ||
                WorkspaceReferences.HasHiddenControls(executable) ||
                host.RedactCredentials(executable) != executable)
            {
                sheet.Fail(new ArgumentException("Enter a full local path to a trusted Codex executable."));
                path.Focus();
                return;
            }
            if (action == CodexOperation.Chat && !host.ValidCodexModel(requested))
            {
                sheet.Fail(new ArgumentException("Enter a model ID using letters, numbers, periods, underscores and hyphens."));
                model.Focus();
                return;
            }
            if (action is CodexOperation.Chat or CodexOperation.Login && host.Pause.IsPaused)
            {
                sheet.Fail(new InvalidOperationException("Resume new work on this device first."));
                return;
            }
            busy = true;
            sheet.Error.IsVisible = false;
            controls.IsVisible = launch.IsVisible = false;
            sheet.Cancel.Content = "Cancel";
            notice.Text = "Checking the selected executable…";
            work = ExecuteAsync(action, executable, requested);
        }

        async Task ExecuteAsync(CodexOperation action, string executable, string requested)
        {
            bool reviewed = false;
            bool asked = false;
            bool active = true;
            bool Valid() => active && sheet.IsVisible && current() && !token.IsCancellationRequested &&
                path.Text == executable && (action != CodexOperation.Chat || model.Text == requested);

            async Task<bool> Approve(ApprovalRequest request, CancellationToken ct) =>
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (!Valid() || asked || request.ToolName != "codex_start" || ct.IsCancellationRequested) return false;
                    asked = true;
                    string verb = action switch
                    {
                        CodexOperation.Login => "Sign in",
                        CodexOperation.Logout => "Sign out",
                        CodexOperation.Chat => "Start chat",
                        _ => "Check status"
                    };
                    var review = new Sheet("Review Codex access", verb, 670, 624);
                    review.Form.Children.Add(Ui.Label(request.Description));
                    review.Form.Children.Add(ModelDetails(request.Details));
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, token);
                    reviewed = await review.OpenAsync(sheet, review.Cancel, stop.Token, this) &&
                        !stop.IsCancellationRequested && Valid();
                    if (reviewed) notice.Text = "Waiting for Codex…";
                    return reviewed;
                });

            async Task Display(CodexDeviceCode challengeCode, CancellationToken ct)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var value = challengeCode.UserCode;
                    if (!Valid() || !reviewed || displaying || action != CodexOperation.Login || ct.IsCancellationRequested ||
                        challengeCode.VerificationUrl != "https://auth.openai.com/codex/device" ||
                        value.Length != 9 || value[4] != '-' || !value.Where((_, i) => i != 4).All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c)))
                        throw new InvalidOperationException();
                    displaying = true;
                    notice.Text = "";
                    address.Text = challengeCode.VerificationUrl;
                    code.Text = value;
                    challenge.IsVisible = true;
                    sheet.Cancel.Content = "Cancel sign-in";
                    sheet.Cancel.Focus();
                });
            }

            try
            {
                if (action == CodexOperation.Chat)
                {
                    ChatAction start = StartCodexChat ?? host.StartCodexAsync;
                    var chat = await Task.Run(() => start(executable, requested, Approve, token), token);
                    if (chat == null) return;
                    if (!Valid() || !reviewed || chat.Model != requested)
                    {
                        await chat.DisposeAsync();
                        throw new InvalidOperationException();
                    }
                    result = chat;
                    sheet.Close(true);
                }
                else
                {
                    AccountAction account = CodexAccount ?? host.CodexAccountAsync;
                    var answer = await Task.Run(() => account(executable, action, Approve,
                        action == CodexOperation.Login ? Display : null, token), token);
                    if (answer != null && Valid() && reviewed)
                        status.Text = answer.SignedIn ? "Signed in to Codex in this profile." : "Signed out of Codex in this profile.";
                }
            }
            catch (Exception error)
            {
                if (sheet.IsVisible && !token.IsCancellationRequested)
                {
                    status.Text = "Account status unknown.";
                    sheet.Fail(error is CodexAccessException hint ? hint :
                        new InvalidOperationException("Codex could not finish this action. Check the binary, isolation support and account status."));
                }
            }
            finally
            {
                active = false;
                HideChallenge();
                notice.Text = "";
                sheet.Cancel.Content = "Close";
                controls.IsVisible = launch.IsVisible = true;
                busy = false;
            }
        }
    }
}
