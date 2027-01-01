using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal GoalContractHandler? GoalContractReview { get; set; }

    private async Task<SessionGoal?> ReviewGoalAsync(ChatViewModel chat, SessionGoal? goal, GoalCommand command,
        IReadOnlyList<string>? criteria, Window parent, Func<bool>? editorCurrent = null)
    {
        if (chat.Submitting || goal?.Status == GoalStatus.Running || chat.Fast != null || chat.Reasoning != null)
        {
            chat.Warning = GoalContractHint;
            return null;
        }
        var host = _host;
        string profile = host.Profile.Name;
        var id = chat.Id;
        var workspace = chat.Workspace;
        var model = chat.Model;
        var files = chat.Files.ToArray();
        var draft = chat.Draft;
        bool drafting = command.Action == GoalAction.Draft;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        bool Current() => !lifetime.IsCancellationRequested && parent.IsVisible && GoalEditorCurrent(chat, host) &&
            chat.Submitting && chat.Id == id && chat.Workspace == workspace && chat.Model == model &&
            chat.Fast == null && chat.Reasoning == null && chat.Draft == draft && chat.Files.SequenceEqual(files) &&
            (parent != this || !chat.PastedInput) && (!drafting || !chat.NeedsProviderReview && files.Length == 0) &&
            (editorCurrent?.Invoke() ?? true);
        void Check(object? sender, EventArgs e)
        {
            if (!Current()) lifetime.Cancel();
        }

        Sheet? progress = null;
        Task<bool>? shown = null;
        bool finished = false, sendApproved = false, saveApproved = false;
        int reviews = 0;
        async Task<bool> Review(ApprovalRequest request, CancellationToken token)
        {
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
            return await OnDispatcherAsync(async () =>
            {
                if (!Current() || pending.IsCancellationRequested) return false;
                bool send = drafting && reviews == 0;
                if (++reviews > (drafting ? 2 : 1) || !send && drafting && !sendApproved ||
                    request.ToolName != (send ? "goal_draft_send" : "goal_contract_save")) return false;
                if (!await ConfirmGoalReviewAsync(progress ?? parent, profile, request, pending.Token) ||
                    pending.IsCancellationRequested || !Current()) return false;
                if (!send) return saveApproved = true;

                progress = new Sheet("Drafting goal contract", null, 580, 280);
                progress.Form.Children.Add(Ui.Label("Waiting for the selected model. You’ll review the proposed contract before saving. " +
                    "Cancelling won’t undo a request already sent."));
                progress.Cancel.Content = "Cancel draft";
                progress.Closed += (_, _) => { if (!finished) lifetime.Cancel(); };
                shown = progress.OpenAsync(parent, progress.Cancel, lifetime.Token, this);
                return sendApproved = progress.IsVisible && Current();
            }, pending.Token);
        }

        var guard = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        chat.Submitting = true;
        try
        {
            if (!Current()) throw new InvalidOperationException();
            if (id == null)
            {
                host.ValidateNewGoalContract(command, model);
                if (!await ConfirmGoalChatAsync(parent, lifetime.Token) || !Current()) return null;
                if (!PrepareLocalChat(chat, "New chat", preserveCommandDraft: true)) return null;
                id = chat.Id;
            }
            if (id == null || !Current()) return null;
            // Keep a changed-then-restored draft from reviving a retired approval.
            chat.PropertyChanged += Check;
            chat.Files.CollectionChanged += Check;
            guard.Tick += Check;
            guard.Start();
            var request = new GoalContractRequest(id, workspace, model, goal?.Revision ?? 0, command, criteria);
            var result = await (GoalContractReview ?? host.ReviewGoalContractAsync)(request, Current, Review, lifetime.Token);
            if (result == null || !Current() || !saveApproved || result.SessionId != id || result.Status != GoalStatus.Paused)
                return null;
            chat.Goal = result;
            chat.ShowNotice("Goal saved paused. Review the run separately when you’re ready.");
            return result;
        }
        catch (OperationCanceledException) { return null; }
        catch (TimeoutException) { chat.Warning = "Goal drafting timed out. Check usage before trying again."; }
        catch (Exception)
        {
            chat.Warning = "Couldn’t confirm the goal change. Reopen this chat and check its saved provider, goal and usage. " +
                "Use plain text without private values.";
        }
        finally
        {
            finished = true;
            guard.Stop();
            chat.PropertyChanged -= Check;
            chat.Files.CollectionChanged -= Check;
            if (progress?.IsVisible == true) progress.Close(false);
            if (shown != null) await shown;
            chat.Submitting = false;
            if (sendApproved && host == _host && !_closing && id != null && id == chat.Id &&
                host.Store.Get(id) is { } session) chat.UpdateUsage(session.InputTokens, session.OutputTokens);
        }
        return null;
    }

    private async Task<bool> ConfirmGoalReviewAsync(Window parent, string profile, ApprovalRequest request, CancellationToken token)
    {
        if (!request.Details.StartsWith($"Profile   {profile}\n", StringComparison.Ordinal)) return false;
        var (title, action) = request.ToolName switch
        {
            "goal_draft_send" => ("Review goal draft", "Send once"),
            "goal_contract_save" => ("Review paused goal", "Save paused"),
            "goal_contract_run" => ("Review goal run", "Run goal"),
            _ => throw new InvalidOperationException()
        };
        var dialog = new Sheet(title, action, 740, 640);
        dialog.Form.Children.Add(Ui.Label(request.Description, "section"));
        dialog.Form.Children.Add(new SelectableTextBlock
        {
            Name = "GoalReviewText", Text = request.Details, FontFamily = Ui.Font("MonoFont"),
            TextWrapping = TextWrapping.Wrap, LineHeight = 22
        });
        return await dialog.OpenAsync(parent, dialog.Cancel, token, this) && !token.IsCancellationRequested;
    }

    private ApprovalHandler GoalRunReview(RequestOwner owner)
    {
        var chat = owner.Chat;
        var draft = chat.Draft;
        var files = chat.Files.ToArray();
        var model = chat.Model;
        var workspace = chat.Workspace;
        string profile = owner.Host.Profile.Name;
        int asked = 0;
        bool Current() => RequestCurrent(owner) && chat == _current && !_settingsOpen && !_checkingClose &&
            chat.Model == model && chat.Workspace == workspace && chat.Draft == draft && chat.Files.SequenceEqual(files) &&
            chat.Fast == null && chat.Reasoning == null && _live?.Chat != chat;
        return (request, token) => Interlocked.Exchange(ref asked, 1) == 0
            ? RequestAsync(owner, "goal", true, async ct => Current() &&
                await ConfirmGoalReviewAsync(this, profile, request, ct) && Current(), token, false)
            : Task.FromResult(false);
    }
}
