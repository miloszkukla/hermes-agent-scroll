using Avalonia.Controls;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task PlanCommandAsync(ChatViewModel chat, string draft)
    {
        if (chat != _current || _closing || _checkingClose || chat.Submitting) return;
        try
        {
            if (chat.Remote || chat.RunsLocalModel || chat.ApiManaged || chat.IsGroup)
                throw new InvalidOperationException("Use /plan in a private local project. The task list is available with /activity.");
            if (chat.Busy || chat.WorkingElsewhere || chat.LocalQueue.Count != 0)
                throw new InvalidOperationException("Finish the current turn and review any queued messages before planning.");
            if (chat.Files.Count != 0)
                throw new InvalidOperationException("Planning accepts text only. Send or remove the staged attachments first.");
            string task = draft.Trim()[5..].Trim();
            if (task.Length == 0 && chat.Id == null)
                throw new InvalidOperationException("Enter /plan followed by the task, or open a project conversation.");
            if (HoldNewWork(chat)) return;
            if (chat.Workspace == null)
                throw new InvalidOperationException("Start a chat in a project folder first. Use Ctrl+O to choose a project.");
            if (string.IsNullOrWhiteSpace(chat.Model))
            {
                await SetUpModelAsync();
                return;
            }
            var host = _host;
            if (chat.Id is { } existing && host.ReviewProvider(existing).NeedsConfirmation)
            {
                chat.NeedsProviderReview = true;
                await ChooseModelAsync();
                return;
            }
            host.ValidateModel(chat.Model);
            if (!PrepareLocalChat(chat, AgentHost.TitleFrom(task))) return;
            var id = chat.Id!;
            var model = chat.Model;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            chat.Turn = cts;
            chat.Busy = true;
            chat.Warning = null;
            chat.Activity = "Preparing a read-only project plan…";
            try
            {
                var callbacks = new TurnCallbacks(
                    Approve: (request, ct) => ApproveAsync(chat, request, ct),
                    Usage: usage => Dispatcher.UIThread.Post(() => chat.AddUsage(usage)),
                    Warning: warning => Dispatcher.UIThread.Post(() => chat.Warning = warning));
                var result = await Task.Run(() => host.PlanAsync(id, task, callbacks, cts.Token, model), cts.Token);
                if (_closing || host != _host || chat.Id != id) return;
                if (_current != chat && result.Path == null)
                {
                    chat.Warning = "Planning finished while you were away. No plan was saved.";
                    return;
                }
                if (!result.Clarification && chat.Draft == draft)
                {
                    chat.Draft = "";
                    TrySaveEditor(chat);
                }
                if (_current == chat) ShowProjectPlan(result);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                if (!_closing) chat.Warning = "Planning stopped. Nothing was saved.";
            }
            finally
            {
                chat.Busy = false;
                chat.Turn = null;
                chat.Activity = "";
                if (!_closing && _host == host) Run(RefreshAsync);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_closing && !chat.Removed) chat.Warning = Ui.Error(ex);
        }
    }

    private void ShowProjectPlan(ProjectPlan result)
    {
        if (_inspector == "Project plan") HideInspector();
        if (OpenInspector("Project plan") is not { } panel) return;
        panel.Children.Add(Ui.Label(result.Clarification ? "MORE DETAIL NEEDED" :
            result.Path == null ? "PREVIEW ONLY" : "PLAN SAVED", "signal"));
        panel.Children.Add(Ui.Label(result.Path ?? (result.Clarification
            ? "Edit the task in the composer and run /plan again."
            : "No file was created. Copy this preview before closing the panel."), "muted"));
        if (!result.Clarification)
            panel.Children.Add(Ui.Row(Ui.Button("Copy Markdown", (s, _) =>
                Run(() => Ui.CopyAsync((Button)s!, result.Markdown)), "outline")));
        panel.Children.Add(CodeText(result.Markdown));
    }
}
