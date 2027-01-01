using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application;

public sealed record SideJobHandle(string Id, Task<SideJobReceipt> Completion);

public sealed class SideJobBusyException() : InvalidOperationException(
    "The background task limit has been reached. Wait for a job to finish or stop a specific job.");

public sealed partial class AgentHost
{
    private sealed class OpenSideJob(SideJobPlan plan)
    {
        internal readonly SideJobPlan Plan = plan;
        internal readonly CancellationTokenSource Stop = new();
        internal readonly CancellationTokenSource Generation = new();
        internal readonly TaskCompletionSource<JobResult> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal SideJobLease? Lease;
        internal Task? Stopping;
    }

    private sealed record JobResult(SideJobReceipt Receipt, string? PrivateAnswer, bool TimedOut)
    {
        public override string ToString() => Receipt.ToString();
    }

    private readonly Lock _jobGate = new();
    private readonly HashSet<OpenSideJob> _sideJobs = new();
    private bool _jobsClosed;
    internal TimeSpan SideJobTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Approval and admission honor the caller's token. Once started, stop by exact job ID.</summary>
    public async Task<SideJobHandle?> StartSideJobAsync(string sessionId, SideJobKind kind, string text,
        ApprovalHandler approve, CancellationToken token = default, string? modelOverride = null)
    {
        ArgumentNullException.ThrowIfNull(approve);
        var job = PrepareSideJob(sessionId, kind, text, modelOverride, false, null, token);
        try
        {
            using var approval = CancellationTokenSource.CreateLinkedTokenSource(token, job.Stop.Token);
            approval.CancelAfter(TimeSpan.FromMinutes(5));
            approval.Token.ThrowIfCancellationRequested();
            var allowed = await approve(job.Plan.Consent(), approval.Token).WaitAsync(approval.Token).ConfigureAwait(false);
            approval.Token.ThrowIfCancellationRequested();
            if (!allowed) return null;
            var id = AdmitSideJob(job, null, null, approval.Token);
            return new(id, ReceiptAsync(job.Result.Task));
        }
        finally
        {
            if (job.Lease == null) ReleaseSideJob(job);
        }

        static async Task<SideJobReceipt> ReceiptAsync(Task<JobResult> result) =>
            (await result.ConfigureAwait(false)).Receipt;
    }

    // Synchronous under the session owner's admission lock. No provider work or callbacks run on that lock.
    internal Task<string> RunApiBackgroundAsync(string sessionId, string expectedWorkspace, string text, bool review,
        string operationId, CancellationToken token = default, ApiBackgroundWorkspace? workspaceGuard = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedWorkspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        var job = PrepareSideJob(sessionId, review ? SideJobKind.Review : SideJobKind.Background,
            text, null, true, expectedWorkspace, token);
        try
        {
            workspaceGuard?.Match(Profile, job.Plan.Workspace, job.Plan.Root);
            AdmitSideJob(job, expectedWorkspace, operationId, token);
            return ReadPrivateAnswerAsync(job.Result.Task, token);
        }
        finally
        {
            if (job.Lease == null) ReleaseSideJob(job);
        }

        static async Task<string> ReadPrivateAnswerAsync(Task<JobResult> task, CancellationToken caller)
        {
            var result = await task.ConfigureAwait(false);
            caller.ThrowIfCancellationRequested();
            if (result.TimedOut) throw new TimeoutException("The background task timed out.");
            if (result.Receipt.Status == SideJobStatus.Cancelled) throw new OperationCanceledException(caller);
            return result.Receipt.Status == SideJobStatus.Completed && result.PrivateAnswer != null
                ? result.PrivateAnswer : throw new InvalidOperationException("The background task did not complete.");
        }
    }

    /// <summary>Request a private stop once. The owning host handles cancellation and publishes the final receipt.</summary>
    public bool TryStopSideJob(string sessionId, string jobId)
    {
        lock (_jobGate)
        {
            if (_jobsClosed || !Store.RequestSideJobStop(sessionId, jobId)) return false;
            var job = _sideJobs.SingleOrDefault(j => !j.Plan.Session.ApiManaged && j.Plan.Session.Id == sessionId &&
                j.Lease != null && j.Lease.Id == jobId);
            // Another host owns its own cancellation source. Its supervisor observes Stopping.
            if (job != null) job.Stopping ??= StopSideJobAsync(job);
            return true;
        }
    }

    private OpenSideJob PrepareSideJob(string id, SideJobKind kind, string text, string? modelOverride,
        bool api, string? workspace, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        SideJobPlan.Validate(kind, text);
        Pause.EnsureRunning();
        lock (_jobGate)
        {
            ObjectDisposedException.ThrowIf(_jobsClosed, this);
            var review = kind == SideJobKind.Review ? Store.ReadSideQuestion(id, api, workspace, token) : null;
            var (session, route) = review == null ? Store.ReadSideDestination(id, api, workspace) : (review.Session, review.Route);
            if (_sideJobs.Count >= 4 || _sideJobs.Count(j => j.Plan.Session.Id == id) >= (api ? 1 : 2))
                throw new SideJobBusyException();
            if (session.Archived)
                throw new InvalidOperationException("Restore this archived chat before starting a background task.");
            ProviderOptions options;
            Preferences settings;
            string[] secrets;
            HttpClient? portal = null;
            lock (_settingsLock)
            {
                settings = _settings;
                if (_localChat?.SessionId == session.Id || route?.Origin.StartsWith("Local GGUF · ", StringComparison.Ordinal) == true)
                    throw new InvalidOperationException("Background tasks and reviews are unavailable for local GGUF chats.");
                if ((!api || route != null) && route != RouteFor(settings)) throw RouteChanged();
                var model = api ? settings.Model : modelOverride ?? session.Model;
                if (string.IsNullOrWhiteSpace(model)) model = settings.Model;
                if (string.IsNullOrWhiteSpace(model) || model.Length > 512 || model.Any(char.IsControl) ||
                    WorkspaceReferences.HasHiddenControls(model))
                    throw new InvalidOperationException("Choose a model before starting a background task.");
                options = settings.Provider(_temporaryKey, model) with
                {
                    AllowRequestRetries = false, MaxOutputTokens = Math.Min(2048, settings.OutputTokens)
                };
                secrets = KnownSecrets(settings, options.ApiKey);
                _apiPin?.CheckSecrets(secrets);
                if (ClientFor(options) != _client) portal = Portal.CreateSideClient();
            }
            try
            {
                var job = new OpenSideJob(SideJobPlan.Create(Profile, session, route, kind, text,
                    review, settings, options, secrets, portal, token));
                _sideJobs.Add(job);
                return job;
            }
            catch
            {
                portal?.Dispose();
                throw;
            }
        }
    }

    private string AdmitSideJob(OpenSideJob job, string? workspace, string? operationId, CancellationToken token)
    {
        lock (_jobGate)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_jobsClosed, this);
            var plan = job.Plan;
            plan.Recheck(Profile);
            lock (_settingsLock)
            {
                if (plan.Workspace != null && (_settings.Docker != null || _settings.Ssh != null ||
                    !_settings.Allows(Toolset.Files) || !plan.Session.ApiManaged && _settings.Access == AccessMode.Chat))
                    throw new InvalidOperationException("Workspace permissions changed during background approval.");
                _apiPin?.CheckSecrets(plan.Secrets);
            }
            Pause.EnsureRunning();
            token.ThrowIfCancellationRequested();
            job.Lease = Store.TryStartSideExecution(plan.Session, plan.Route, plan.Kind, plan.Options.Model,
                plan.Review, plan.Secrets, workspace, operationId) ?? throw new SideJobBusyException();
            plan.Review = null;
            _ = SuperviseSideJobAsync(job, job.Lease, operationId == null ? CancellationToken.None : token);
            return job.Lease.Id;
        }
    }

    private async Task SuperviseSideJobAsync(OpenSideJob job, SideJobLease lease, CancellationToken caller)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(job.Stop.Token, caller);
        lifetime.CancelAfter(SideJobTimeout);
        var generation = job.Generation;
        var run = Task.Run(RunAsync, CancellationToken.None);
        var status = SideJobStatus.Failed;
        string? text = null;
        Task stopping = Task.CompletedTask;
        try
        {
            // Other clients can archive or delete while a provider is waiting for its first byte.
            while (!run.IsCompleted)
            {
                await Task.WhenAny(run, Task.Delay(500, lifetime.Token)).ConfigureAwait(false);
                lifetime.Token.ThrowIfCancellationRequested();
                if (!run.IsCompleted) CheckOwner();
            }
            (status, text) = await run.ConfigureAwait(false);
            CheckOwner();
        }
        catch (OperationCanceledException) { stopping = CancelAsync(generation); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A failed ownership probe must also stop the underlying generation.
            if (!run.IsCompleted) stopping = CancelAsync(generation);
        }

        lock (_jobGate)
        {
            bool cancelled = job.Stop.IsCancellationRequested || caller.IsCancellationRequested || _jobsClosed;
            bool timedOut = !cancelled && lifetime.IsCancellationRequested;
            if (cancelled) status = SideJobStatus.Cancelled;
            else if (timedOut) status = SideJobStatus.Incomplete;
            bool exited = run.IsCompleted;
            if (exited) _sideJobs.Remove(job);
            SettleSideJob(job, lease, status, text, timedOut, retainExecution: !exited);
        }

        // Even a provider ignoring cancellation cannot free a slot for unlimited new work.
        try { await Task.WhenAll(run, stopping).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        finally { ReleaseSideJob(job); }

        async Task<(SideJobStatus, string?)> RunAsync()
        {
            var plan = job.Plan;
            lifetime.Token.ThrowIfCancellationRequested();
            CheckOwner();
            var provider = plan.Portal == null ? _createProvider(plan.Options) : new HttpChatProvider(plan.Portal, plan.Options);
            lifetime.Token.ThrowIfCancellationRequested();
            return await SideJobExecution.RunAsync(Profile, plan, provider, Charge, generation.Token, CheckOwner).ConfigureAwait(false);
        }

        void CheckOwner()
        {
            lifetime.Token.ThrowIfCancellationRequested();
            lock (_jobGate)
            {
                if (!_jobsClosed && !job.Result.Task.IsCompleted && Store.IsSideJobActive(lease)) return;
                job.Stopping ??= StopSideJobAsync(job);
                throw new OperationCanceledException(job.Stop.Token);
            }
        }

        void Charge(TokenUsage usage)
        {
            lock (_jobGate)
            {
                if (_jobsClosed || job.Result.Task.IsCompleted || !Store.TryAddSideJobUsage(lease, usage))
                    throw new InvalidOperationException("The background reservation is no longer active.");
            }
        }
    }

    // Call while holding _jobGate. No completion or cancellation subscriber runs inline on this lock.
    private void SettleSideJob(OpenSideJob job, SideJobLease lease, SideJobStatus status, string? text, bool timedOut,
        bool retainExecution)
    {
        if (job.Result.Task.IsCompleted) return;
        try
        {
            var answer = status == SideJobStatus.Completed ? text : null;
            if (Store.FinishSideJob(lease, status, lease.Api ? null : answer, job.Plan.OmitFromSummary, retainExecution))
            {
                job.Result.TrySetResult(new(lease.Receipt, lease.Api && lease.Receipt.Status == SideJobStatus.Completed ?
                    answer : null, timedOut));
                return;
            }
            if (!Store.IsSideJobActive(lease))
            {
                // A deleted parent has no durable receipt. Never recreate the row or publish its old output.
                var revoked = lease.Receipt with { Status = SideJobStatus.Cancelled, Summary = null, FinishedAt = DateTimeOffset.UtcNow };
                job.Result.TrySetResult(new(revoked, null, false));
                return;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        job.Result.TrySetException(new InvalidOperationException("The background task receipt could not be saved."));
    }

    private static Task StopSideJobAsync(OpenSideJob job) =>
        Task.WhenAll(CancelAsync(job.Stop), CancelAsync(job.Generation));

    private void ReleaseSideJob(OpenSideJob job)
    {
        lock (_jobGate) _sideJobs.Remove(job);
        job.Lease?.Dispose();
        job.Plan.Dispose();
        if (job.Stopping is { IsCompleted: false } stopping) _ = AfterStopAsync(stopping);
        else DisposeTokens();

        async Task AfterStopAsync(Task task)
        {
            await task.ConfigureAwait(false);
            DisposeTokens();
        }

        void DisposeTokens()
        {
            job.Generation.Dispose();
            job.Stop.Dispose();
        }
    }

    private void RevokeSideJobs(string sessionId)
    {
        lock (_jobGate)
            foreach (var job in _sideJobs)
                if (job.Plan.Session.Id == sessionId && job.Lease != null)
                    job.Stopping ??= StopSideJobAsync(job);
    }

    private void CloseSideJobs()
    {
        lock (_jobGate)
        {
            if (_jobsClosed) return;
            _jobsClosed = true;
            foreach (var job in _sideJobs)
            {
                job.Stopping ??= StopSideJobAsync(job);
                if (job.Lease != null)
                    SettleSideJob(job, job.Lease, SideJobStatus.Cancelled, null, false, retainExecution: true);
            }
        }
    }
}
