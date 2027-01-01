using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, string> _jobLabels = new(StringComparer.Ordinal);
    private readonly HashSet<(string Chat, string Task)> _ownedJobs = [];

    private void RequireStoppedBackgroundTasks()
    {
        if (_ownedJobs.Count != 0)
            throw new InvalidOperationException("Finish or stop private background tasks before switching agents or connections. Use /bg in the original chat.");
    }

    private void RestoreBackgroundLabel(ChatViewModel chat) =>
        chat.BackgroundLabel = chat.Id is { } id && !chat.IsGroup && !chat.ApiManaged ? _jobLabels.GetValueOrDefault(id) : null;

    private void JobNotice(ChatViewModel chat, string id, string label, bool finished = false)
    {
        if (_closing || chat.Removed) return;
        _jobLabels[id] = label;
        var active = _open.GetValueOrDefault(id) ?? chat;
        active.BackgroundLabel = label;
        if (finished) MarkUpdated(active);
    }

    private async Task BackgroundCommandAsync(ChatViewModel chat, string draft)
    {
        if (chat != _current || _closing || _checkingClose || chat.Submitting) return;
        var host = _host;
        var client = _gateway;
        try
        {
            if (chat.IsGroup || chat.RunsLocalModel || chat.ApiManaged || chat.Removed || chat.Archived)
                throw new InvalidOperationException("Use background tasks in an active direct chat.");
            var fields = draft.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var verb = fields[0].ToLowerInvariant();
            var command = BackgroundCommand.Parse(verb, fields.Length == 2 ? fields[1] : verb == "/review" ? "" : "--list");
            chat.Warning = null;
            if (command.Action is BackgroundAction.List or BackgroundAction.Show or BackgroundAction.Stop)
            {
                if (chat.Id == null) throw new InvalidOperationException("Start a task in this chat with /bg TASK.");
                if (command.Action == BackgroundAction.Stop)
                    await StopSideJobAsync(chat, command.Value);
                else await ShowBackgroundAsync(command.Action == BackgroundAction.Show ? command.Value : null);
                if (chat.Draft == draft) chat.Draft = "";
                return;
            }
            if (!chat.CanPost || chat.Files.Count > 0 || chat.DraftConflict)
                throw new InvalidOperationException("Use an available conversation with a text-only draft. Resolve any draft conflict first.");
            bool review = command.Action == BackgroundAction.Review;
            if (chat.Id == null && (review || chat.Remote))
                throw new InvalidOperationException("Open a saved conversation before starting this task.");
            if (!chat.Remote)
            {
                if (HoldNewWork(chat)) return;
                if (string.IsNullOrWhiteSpace(chat.Model)) { await SetUpModelAsync(); return; }
                if (chat.Id != null && host.ReviewProvider(chat.Id).NeedsConfirmation)
                {
                    chat.NeedsProviderReview = true;
                    chat.Warning = "Review the model and provider for this conversation first.";
                    return;
                }
                if (chat.Id == null && !PrepareLocalChat(chat, "Background tasks")) return;
            }
            string id = chat.Id!;
            var token = _lifetime.Token;
            var model = chat.Model;
            bool Current() => !_closing && _host == host && _gateway == client && _current == chat && chat.Id == id &&
                chat.Draft == draft && chat.CanPost && !chat.Removed && !chat.Archived && chat.Model == model &&
                chat.Files.Count == 0 && !chat.DraftConflict;
            Task<bool> Approve(ApprovalRequest request, CancellationToken ct) =>
                OnDispatcherAsync(async () =>
                {
                    if (!Current()) return false;
                    var sheet = new Sheet(review ? "Review recent work" : "Start background task",
                        review ? "Start review" : "Start task", 720, 570);
                    sheet.Form.Children.Add(Ui.Label(chat.Title, "section"));
                    sheet.Form.Children.Add(Ui.Label(request.Description));
                    sheet.Form.Children.Add(new SelectableTextBlock
                    {
                        FontFamily = Ui.Font("MonoFont"), Text = request.Details, TextWrapping = TextWrapping.Wrap, FontSize = 13
                    });
                    return await sheet.OpenAsync(this, sheet.Cancel, ct) && Current();
                }, ct);

            chat.Submitting = true;
            string jobId;
            try
            {
                if (chat.Remote)
                {
                    if (client == null) throw new InvalidOperationException("Reconnect to the gateway first.");
                    var result = await StartOwnerJobAsync(chat, client, id, command.Value, review, Approve, token);
                    if (result == null) return;
                    jobId = result;
                }
                else
                {
                    var kind = review ? SideJobKind.Review : SideJobKind.Background;
                    var job = await Task.Run(() => host.StartSideJobAsync(id, kind, command.Value, Approve, token, model), token);
                    if (job == null || token.IsCancellationRequested || _closing || _host != host) return;
                    jobId = job.Id;
                    _ownedJobs.Add((id, jobId));
                    JobNotice(chat, id, review ? "Review running" : "Background task running");
                    Run(() => FollowLocalJobAsync(chat, host, id, job, token));
                }
            }
            finally { chat.Submitting = false; }
            if (token.IsCancellationRequested || host != _host || client != _gateway || chat.Id != id || _closing) return;
            if (chat.Draft == draft) chat.Draft = "";
            if (_current == chat) await ShowBackgroundAsync(jobId);
            Run(RefreshAsync);
        }
        catch (OperationCanceledException) when (_closing || _lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (host == _host && client == _gateway && !_closing && !chat.Removed) chat.Warning = Ui.Error(ex);
        }
    }

    private async Task FollowLocalJobAsync(ChatViewModel chat, AgentHost host, string id, SideJobHandle job, CancellationToken token)
    {
        try
        {
            // Window teardown waits on UI tasks, then disposes the host and stops its independent jobs.
            var result = await job.Completion.WaitAsync(token);
            if (token.IsCancellationRequested || _closing || host != _host || _gateway != null || chat.Removed) return;
            var name = result.Kind == SideJobKind.Review ? "Review" : "Background task";
            JobNotice(chat, id, name + " · " + JobStatus(result.Status), true);
            if (_open.TryGetValue(id, out var active) && !active.Busy && host.Store.Get(id) is { } stored)
            {
                active.UpdateUsage(stored.InputTokens, stored.OutputTokens);
                if (_current == active) RefreshHeader();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!token.IsCancellationRequested && host == _host && _gateway == null)
                JobNotice(chat, id, "Check task status", true);
        }
        finally { _ownedJobs.Remove((id, job.Id)); }
    }

    private static string JobStatus(SideJobStatus status) => status switch
    {
        SideJobStatus.Stopping => "Stopping",
        SideJobStatus.Completed => "Complete",
        SideJobStatus.Cancelled => "Cancelled",
        SideJobStatus.Failed => "Failed",
        SideJobStatus.Interrupted => "Interrupted",
        SideJobStatus.Incomplete => "Incomplete",
        _ => "Running"
    };
}
