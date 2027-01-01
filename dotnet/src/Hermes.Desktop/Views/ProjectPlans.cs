using Avalonia.Controls;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task ProjectCommandAsync(ChatViewModel chat, string draft)
    {
        if (chat != _current || _closing || _checkingClose || chat.Submitting) return;
        bool init = Matches(draft.AsSpan().TrimStart(), "/init");
        try
        {
            if (chat.Remote || chat.RunsLocalModel || chat.ApiManaged || chat.IsGroup)
                throw new InvalidOperationException("Use /plan or /init in a private local project. The task list is available with /activity.");
            if (chat.Busy || chat.WorkingElsewhere || chat.LocalQueue.Count != 0)
                throw new InvalidOperationException("Finish the current turn and review any queued messages before inspecting the project.");
            if (chat.Files.Count != 0)
                throw new InvalidOperationException("Send or remove the staged attachments before inspecting the project.");
            string task = draft.Trim()[5..].Trim();
            if (!init && task.Length == 0 && chat.Id == null)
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
            if (!PrepareLocalChat(chat, init ? "Project guidance" : AgentHost.TitleFrom(task))) return;
            var id = chat.Id!;
            var model = chat.Model;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            chat.Turn = cts;
            chat.Busy = true;
            chat.Warning = null;
            chat.Activity = init ? "Reviewing project guidance…" : "Preparing a read-only project plan…";
            try
            {
                var callbacks = new TurnCallbacks(
                    Approve: (request, ct) => ApproveAsync(chat, request, ct),
                    Usage: usage => Dispatcher.UIThread.Post(() => chat.AddUsage(usage)),
                    Warning: warning => Dispatcher.UIThread.Post(() => chat.Warning = warning));
                ProjectGuidance? guidance = null;
                ProjectPlan? plan = null;
                if (init)
                    guidance = await Task.Run(() => host.InitializeProjectAsync(id, task, callbacks, cts.Token, model), cts.Token);
                else
                    plan = await Task.Run(() => host.PlanAsync(id, task, callbacks, cts.Token, model), cts.Token);
                if (_closing || host != _host || chat.Id != id) return;
                if (_current != chat && (plan?.Path ?? guidance?.Path) == null)
                {
                    chat.Warning = "Project inspection finished while you were away. No file was saved.";
                    return;
                }
                if (plan?.Clarification != true && chat.Draft == draft)
                {
                    chat.Draft = "";
                    TrySaveEditor(chat);
                }
                if (_current == chat && guidance != null) ShowGuidance(guidance);
                if (_current == chat && plan != null) ShowProjectPlan(plan);
            }
            catch (ProjectInspectionDeclinedException ex) { chat.Warning = ex.Message; }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                if (!_closing) chat.Warning = init ? "Project inspection stopped. Nothing was saved." : "Planning stopped. Nothing was saved.";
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

    private void ShowGuidance(ProjectGuidance result)
    {
        if (_inspector == "Project guidance") HideInspector();
        if (OpenInspector("Project guidance") is not { } panel) return;
        panel.Children.Add(Ui.Label(!result.Changed ? "UNCHANGED" :
            result.Path == null ? "PREVIEW ONLY" : result.Existing ? "GUIDANCE UPDATED" : "GUIDANCE CREATED", "signal"));
        panel.Children.Add(Ui.Label(result.Path ?? (result.Changed ? "No file was changed." :
            "The proposed section matches your existing AGENTS.md."), "muted"));
        if (result.Path != null)
            panel.Children.Add(Ui.Label("Start a new chat in this project with project instructions enabled to use the saved guidance. Higher-priority instruction files still apply."));
        panel.Children.Add(Ui.Row(Ui.Button("Copy Markdown", (s, _) =>
            Run(() => Ui.CopyAsync((Button)s!, result.Markdown)), "outline")));
        panel.Children.Add(CodeText(result.Markdown));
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
