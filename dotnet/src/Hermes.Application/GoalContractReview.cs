using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    internal TimeSpan GoalDraftTimeout { get; init; } = TimeSpan.FromMinutes(2);
    private readonly Lock _goalReviewGate = new();
    private bool _reviewingContract;
    private bool _closeAfterContract;

    // A provider can finish after the caller has left. Keep the original ledger
    // and lease alive until the provider and all cancellation callbacks settle.
    private void CloseAfterGoalReview()
    {
        lock (_goalReviewGate)
        {
            _closeAfterContract = true;
            if (!_reviewingContract) DisposeMixtureStore();
        }
    }

    private void ReleaseGoalReview()
    {
        lock (_goalReviewGate)
        {
            _reviewingContract = false;
            if (_closeAfterContract) DisposeMixtureStore();
        }
    }

    private void CheckGoalProfile(bool send)
    {
        if (_apiPin != null || _runningAutomations != 0 || _localChat != null || _launchingLocal ||
            _openingCodex || _codexChat != null || _localLifetime.IsCancellationRequested ||
            send && (_temporaryKey != null || !SameEndpoint(_persisted, _settings)) ||
            Profile.Load() with { LastSession = _persisted.LastSession } != _persisted)
            throw ContractChanged();
        if (send) Pause.EnsureRunning();
    }

    private ProviderOptions DraftProvider(string? model)
    {
        model = string.IsNullOrEmpty(model) ? _settings.Model : model;
        SessionStore.CheckParticipant(new(RouteFor(_settings), model));
        return _settings.Provider(model: model) with
        {
            AllowRequestRetries = false, ReasoningEffort = null,
            MaxOutputTokens = Math.Min(2048, _settings.OutputTokens)
        };
    }

    private (LiveBoundary Boundary, long Revision)? ContractRunBoundary(string id)
    {
        lock (_settingsLock)
        {
            CheckGoalProfile(send: true);
            var snapshot = Store.ReviewModel(id);
            if (snapshot.Boundary is { Automatic: true } or { Queued: true } ||
                snapshot.Boundary.Route != RouteFor(_settings) || Store.HasActivePrivateJob(id))
                throw ContractChanged();
            return snapshot;
        }
    }

    internal void ValidateNewGoalContract(GoalCommand command, string? model)
    {
        lock (_settingsLock)
        {
            bool send = command.Action == GoalAction.Draft;
            CheckGoalProfile(send);
            ValidateGoal(command.Text, []);
            if (send)
            {
                var route = DraftProvider(model);
                var secrets = KnownSecrets(_settings, route.ApiKey);
                GoalDrafter.Validate(command.Text, secrets, _settings.ContextWindow - route.MaxOutputTokens);
                _ = ReviewContractSend(command.Text, route, secrets, ClientFor(route) != _client);
            }
            else
            {
                if (command.Action is not (GoalAction.Set or GoalAction.Start)) throw ContractChanged();
                if (command.Contract != null)
                    _ = ContractText(command.Contract.Describe(), KnownSecrets(_settings, _temporaryKey));
            }
        }
    }

    internal async Task<SessionGoal?> ReviewGoalContractAsync(GoalContractRequest request, Func<bool> current,
        ApprovalHandler approval, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SessionId);
        token.ThrowIfCancellationRequested();
        request = request with { Criteria = request.Criteria?.ToArray() };
        if (!current()) throw ContractChanged();
        lock (_goalReviewGate)
        {
            if (_reviewingContract || _closeAfterContract) throw ContractChanged();
            _reviewingContract = true;
        }

        GoalReview? review = null;
        try
        {
            review = new(this, request, current, approval, token);
            return await review.RunAsync();
        }
        catch (OperationCanceledException) { throw; }
        catch (DispatchPausedException) { throw; }
        catch (TimeoutException)
        {
            throw new TimeoutException("The goal review timed out. Check usage before deciding whether to try again.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidOperationException("Could not save this goal. Check the chat, contract and provider. " +
                "A draft request may have incurred charges. No goal was started.");
        }
        finally
        {
            if (review == null) ReleaseGoalReview();
            else _ = review.CloseAsync();
        }
    }

    private sealed partial class GoalReview(AgentHost host, GoalContractRequest request, Func<bool> current,
        ApprovalHandler approval, CancellationToken caller)
    {
        private readonly SynchronizationContext? _context = SynchronizationContext.Current;
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(
            caller, host._localLifetime.Token);
        private readonly CancellationTokenSource _dispatch = new();
        private FileStream? _owner;
        private WorktreePins? _pins;
        private FileAccessPolicy.FileStamp _identity;
        private (LiveBoundary Boundary, long Revision) _chat;
        private Preferences _settings = null!;
        private Preferences _saved = null!;
        private string[] _secrets = [];
        private ProviderOptions? _provider;
        private HttpClient? _portal;
        private Task _call = Task.CompletedTask;
        private bool Drafting => request.Command.Action == GoalAction.Draft;

        internal async Task<SessionGoal?> RunAsync()
        {
            _stop.CancelAfter(TimeSpan.FromMinutes(15));
            var token = _stop.Token;
            var id = request.SessionId;
            var path = host.LeasePath(id);
            _pins = new(token);
            _pins.BindRoot(host.Profile.Home);
            _pins.File(host.Profile.SettingsPath, 1024 * 1024, optional: true);
            FileAccessPolicy.RejectLinkedAncestors(path);
            if (File.Exists(path) && !FileAccessPolicy.IsRegular(path)) throw ContractChanged();
            _owner = Claim(host.Profile.Home, id);
            _identity = FileAccessPolicy.Stamp(path);
            _chat = host.Store.ReviewModel(id);
            var prior = host.Store.GetGoal(id);
            lock (host._settingsLock)
            {
                _settings = host._settings;
                _saved = host._persisted;
                host.CheckGoalProfile(Drafting);
                var b = _chat.Boundary;
                if (b.Workspace != request.Workspace || b.Automatic || b.Queued || b.Route != RouteFor(_settings) ||
                    request.Model != null && request.Model != (b.Model ?? _settings.Model)) throw ContractChanged();
                if (Drafting)
                {
                    _provider = host.DraftProvider(b.Model);
                    if (host.ClientFor(_provider) != host._client) _portal = host.Portal.CreateSideClient();
                }
                _secrets = KnownSecrets(_settings, _provider?.ApiKey ?? host._temporaryKey);
                Check(token);
            }

            GoalContract? generated = null;
            if (_provider != null)
            {
                var objective = request.Command.Text;
                int budget = _settings.ContextWindow - _provider.MaxOutputTokens;
                GoalDrafter.Validate(objective, _secrets, budget);
                if (!await ConfirmAsync(host.ReviewContractSend(objective, _provider, _secrets, _portal != null), token))
                    return null;
                generated = await AskAsync(objective, budget, token);
                Check(token);
            }

            var goal = host.ProposedContract(request, prior, generated);
            if (!await ConfirmAsync(host.ReviewContractSave(prior, goal, _secrets), token)) return null;
            lock (host._settingsLock)
            {
                Check(token);
                return host.Store.PublishGoalContract(_chat.Boundary, _chat.Revision, request.ExpectedRevision,
                    goal.Text, goal.Criteria, goal.Turns, goal.Contract, goal.Replace, token);
            }
        }

        private async Task<bool> ConfirmAsync(ApprovalRequest prompt, CancellationToken token)
        {
            if (!current()) throw ContractChanged();
            Check(token);
            if (!await approval(prompt, token).WaitAsync(token)) return false;
            if (!current()) throw ContractChanged();
            Check(token);
            return true;
        }

        private void Check(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _stop.Token.ThrowIfCancellationRequested();
            _pins!.Verify();
            var id = request.SessionId;
            FileAccessPolicy.RejectLinkedAncestors(host.LeasePath(id));
            if (FileAccessPolicy.Stamp(host.LeasePath(id)) != _identity) throw ContractChanged();
            lock (host._settingsLock)
            {
                host.CheckGoalProfile(Drafting);
                if (!ReferenceEquals(host._settings, _settings) || !ReferenceEquals(host._persisted, _saved) ||
                    _provider != null && _provider != host.DraftProvider(_chat.Boundary.Model) ||
                    !_secrets.SequenceEqual(KnownSecrets(_settings, _provider?.ApiKey ?? host._temporaryKey)) ||
                    host.Store.ReviewModel(id) != _chat || (host.Store.GetGoal(id)?.Revision ?? 0) != request.ExpectedRevision ||
                    host.Store.HasActivePrivateJob(id)) throw ContractChanged();
                lock (host._liveGate)
                    if (host._liveGrants.TryGetValue(id, out var invitation) && !invitation.Share.Closed)
                        throw ContractChanged();
                if (!host._jobGate.TryEnter()) throw ContractChanged();
                try { if (host._sideJobs.Any(job => job.Plan.Session.Id == id)) throw ContractChanged(); }
                finally { host._jobGate.Exit(); }
                if (!host._sideGate.TryEnter()) throw ContractChanged();
                try { if (host._sideSessions.Contains(id)) throw ContractChanged(); }
                finally { host._sideGate.Exit(); }
            }
        }

        internal async Task CloseAsync()
        {
            try
            {
                if (!_call.IsCompleted) await CancelAsync(_dispatch).ConfigureAwait(false);
                await _call.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            finally
            {
                _portal?.Dispose();
                _owner?.Dispose();
                _pins?.Dispose();
                _stop.Dispose();
                _dispatch.Dispose();
                host.ReleaseGoalReview();
            }
        }
    }
}
