using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    // Results belong only to the client and the direct chat where the request was approved.
    private readonly List<OwnerJob> _ownerJobs = [];

    private sealed class OwnerJob(string id, ChatViewModel chat, GatewayBackgroundRequest request, CancellationTokenSource stop)
    {
        internal readonly string Id = id;
        internal readonly ChatViewModel Chat = chat;
        internal readonly bool Review = request.Review;
        internal readonly bool Private = request.PrivateReply;
        internal readonly DateTimeOffset Started = DateTimeOffset.Now;
        internal readonly CancellationTokenSource Stop = stop;
        internal GatewayBackgroundRequest? Request = request;
        internal string Status = "Running";
        internal string? Answer;
    }

    private void ResetRemoteJobs()
    {
        if (_inspector == "Background tasks") HideInspector();
        foreach (var job in _ownerJobs)
        {
            if (job.Request != null) job.Stop.Cancel();
            job.Chat.BackgroundLabel = null;
            if (job.Chat.Id != null) _jobLabels.Remove(job.Chat.Id);
        }
        _ownerJobs.Clear();
    }

    private async Task<string?> StartOwnerJobAsync(ChatViewModel chat, GatewayClient client, string id, string text,
        bool review, ApprovalHandler approve, CancellationToken token)
    {
        if (_host.RedactCredentials(text) != text)
            throw new ArgumentException("Remove sensitive values before sending a task to the gateway.");
        var request = client.PrepareBackground(id, text, review);
        string permissions = request.PrivateReply ?
            "The native owner can read and search its approved project. The result is private to this connection. " +
            "Leaving the session can interrupt this work." :
            "The gateway can use its full configured tools. It may change files or run commands. " +
            "The owner can save a separate conversation and broadcast the answer to other viewers. " +
            "This window can only stop waiting.";
        string detail = $"Gateway   {request.Endpoint}\nProfile   {request.Profile}\nConnection   {request.Scope}\nChat   {request.SessionId}\n" +
            (request.Workspace != null ? $"Project   {request.Workspace}\n" : "") +
            (review ? "The owner can examine recent conversation text.\n" : "") +
            "Provider charges may apply.\n\n" + request.Text;
        if (!await approve(new(review ? "review" : "background", permissions, detail), token)) return null;
        token.ThrowIfCancellationRequested();
        if (client != _gateway || chat != _current || chat.Id != id || _closing) return null;
        var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var admitted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = client.RunBackgroundAsync(request, stop.Token, taskId => admitted.TrySetResult(taskId));
        try
        {
            await Task.WhenAny(admitted.Task, result);
            if (!admitted.Task.IsCompletedSuccessfully) await result;
            if (!admitted.Task.IsCompletedSuccessfully)
                throw new InvalidDataException("The owner did not identify this task.");
            var job = new OwnerJob(await admitted.Task, chat, request, stop);
            if (_closing || _gateway != client || !client.IsConnected || !_open.TryGetValue(id, out var current) || current != chat)
                throw new InvalidOperationException("The connection changed. The previous owner may still run this task.");
            _ownerJobs.Insert(0, job);
            JobNotice(chat, id, review ? "Review running" : "Background task running");
            Run(() => FollowOwnerJobAsync(job, client, id, result));
            return job.Id;
        }
        catch
        {
            stop.Cancel();
            stop.Dispose();
            _ = result.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }
    }

    private async Task FollowOwnerJobAsync(OwnerJob job, GatewayClient client, string id, Task<GatewayBackgroundAnswer> result)
    {
        try
        {
            var answer = await result;
            if (answer.TaskId != job.Id || answer.SessionId != id || answer.PrivateReply != job.Private ||
                answer.Review != job.Review) throw new InvalidDataException("This result belongs to another task.");
            job.Status = "Complete";
            job.Answer = answer.Silent ? "The owner returned no visible text." : _host.RedactCredentials(answer.Text);
        }
        catch (OperationCanceledException)
        {
            job.Status = job.Stop.IsCancellationRequested ? "Stopped waiting" : "Cancelled";
            if (job.Stop.IsCancellationRequested) job.Answer = "The remote task may still run.";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            job.Status = "Unconfirmed";
            job.Answer = "The result could not be confirmed. The remote task may still run. Nothing was resubmitted.";
        }
        finally
        {
            job.Request = null;
            job.Stop.Dispose();
        }
        if (_closing || _gateway != client || !_ownerJobs.Contains(job)) return;
        JobNotice(job.Chat, id, (job.Review ? "Review" : "Background task") + " · " + job.Status, true);
        foreach (var old in _ownerJobs.Where(item => item.Request == null).Skip(32).ToArray())
            _ownerJobs.Remove(old);
    }

    private async Task StopSideJobAsync(ChatViewModel chat, string jobId)
    {
        if (chat != _current || _closing || chat.Removed || chat.Id is not { } id) return;
        if (!chat.Remote)
        {
            if (!_ownedJobs.Contains((id, jobId)) || !_host.TryStopSideJob(id, jobId))
                throw new InvalidOperationException("This task has ended or belongs to another client. Review /bg for its status.");
            return;
        }
        var job = _ownerJobs.FirstOrDefault(item => item.Chat == chat && item.Id == jobId);
        if (_gateway == null || job?.Request is not { } request)
            throw new InvalidOperationException("There is no active task with that ID on this connection.");
        if (!request.CanCancel)
        {
            await job.Stop.CancelAsync();
            return;
        }
        if (await _gateway.CancelBackgroundAsync(request, job.Id, _lifetime.Token) && job.Request != null)
            job.Status = "Stopping";
    }
}
