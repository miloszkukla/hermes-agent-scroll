using Hermes.Core;
using Hermes.Portal;
using Hermes.Routines;
using Hermes.Runtime;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    private const string NoRepeat = "No suggestion was saved.";
    private const string RepeatUnavailable = "Use an idle private chat with a completed read-only local file task. " +
        "Enable Files and Routines, clear pending inputs and check the chat's provider. " + NoRepeat;

    /// <summary>Operator initiated. No normal turn, background process or scheduler calls this method.</summary>
    public async Task<string> SuggestRoutineAsync(string sessionId, ApprovalHandler approve, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(approve);
        token.ThrowIfCancellationRequested();
        Pause.EnsureRunning();
        if (!Guid.TryParseExact(sessionId, "N", out _)) return RepeatUnavailable;
        CancellationTokenSource lifetime;
        lock (_sideGate)
        {
            ObjectDisposedException.ThrowIf(_sideClosed, this);
            if (_sideSessions.Count >= 4 || !_sideSessions.Add(sessionId)) return RepeatUnavailable;
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _sideLifetime.Token);
        }
        using (lifetime)
        {
            try { return await OfferRepeatAsync(sessionId, approve, lifetime.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { throw; }
            catch (DispatchPausedException) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Both the transcript and provider exceptions can carry sensitive data.
                lifetime.Token.ThrowIfCancellationRequested();
                return RepeatUnavailable;
            }
            finally { lock (_sideGate) _sideSessions.Remove(sessionId); }
        }
    }

    private async Task<string> OfferRepeatAsync(string id, ApprovalHandler approve, CancellationToken token)
    {
        string leasePath = LeasePath(id);
        FileAccessPolicy.RejectLinkedAncestors(leasePath);
        if (File.Exists(leasePath) && !FileAccessPolicy.IsRegular(leasePath)) return RepeatUnavailable;
        using var lease = Claim(id);
        var leaseStamp = FileAccessPolicy.Stamp(leasePath);
        var selection = Store.SelectPrivate(id, idOnly: true, exact: true);
        var snapshot = Store.ReadSideQuestion(id, token: token);
        var session = snapshot.Session;
        if (selection.Id != id || selection.Tail != snapshot.LastSequence || selection.Route == null ||
            selection.Route != snapshot.Route || session.Workspace is not { } workspace ||
            selection.Route.Origin.StartsWith("Local GGUF · ", StringComparison.Ordinal))
            return RepeatUnavailable;

        var route = AutomationDestination(session, null);
        var secrets = RepeatSecrets(route.Settings, route.Secrets);
        if (route.Provider.ApiKey == null && NousPortal.IsInferenceEndpoint(route.Provider.BaseUrl))
            return "Choose a direct provider connection for repeat suggestions. " + NoRepeat;
        using var project = new ApiBackgroundWorkspace(Profile, workspace);
        var page = Store.HistoryPage(id, limit: 36, maxBytes: 512 * 1024, token: token) ??
            throw new InvalidOperationException();
        var task = RepeatTask.FromChat(page, snapshot, secrets, token);
        string key = task.Key(Profile, workspace, secrets);
        string files = task.FileIdentity(workspace);
        if (!Routines.CanSuggest(key))
            return "This task was already suggested or the suggestion inbox is full. " + NoRepeat;

        var options = route.Provider with
        {
            MaxOutputTokens = Math.Min(512, route.Provider.MaxOutputTokens), AllowRequestRetries = false, ReasoningEffort = null
        };
        var evaluation = task.Evaluation(Profile, options, secrets, route.Settings.ContextWindow, workspace);
        void Verify()
        {
            token.ThrowIfCancellationRequested();
            Pause.EnsureRunning();
            FileAccessPolicy.RejectLinkedAncestors(leasePath);
            FileAccessPolicy.CheckPlanHandle(lease.SafeFileHandle, leaseStamp);
            if (FileAccessPolicy.Stamp(leasePath) != leaseStamp || Store.OpenPrivate(selection).Archived ||
                Store.QueuedInputs(id).Count != 0 || Routines.IsRoutineSession(id) ||
                Store.GetGoal(id)?.Status == GoalStatus.Running || Store.GetLoop(id)?.Status == LoopStatus.Running ||
                _sessions.TryGetValue(id, out var tools) && tools.Tools.Activity().Processes.Any(p => p.Status == "running"))
                throw new InvalidOperationException();
            lock (_jobGate)
                if (_sideJobs.Any(job => job.Plan.Session.Id == id)) throw new InvalidOperationException();
            lock (_settingsLock)
            {
                if (_localChat?.SessionId == id || _apiPin != null) throw new InvalidOperationException();
                CheckAutomationDestination(id, route);
                if (!secrets.SequenceEqual(RepeatSecrets(_settings, route.Secrets))) throw new InvalidOperationException();
            }
            project.Check();
            if (key != task.Key(Profile, workspace, secrets) || files != task.FileIdentity(workspace) ||
                !Routines.CanSuggest(key)) throw new InvalidOperationException();
            token.ThrowIfCancellationRequested();
            Pause.EnsureRunning();
        }

        Verify();
        if (!await approve(evaluation.Review, token).WaitAsync(token).ConfigureAwait(false))
            return "Evaluation declined. " + NoRepeat;
        Verify();
        if (evaluation.Review != task.Evaluation(Profile, options, secrets, route.Settings.ContextWindow, workspace).Review)
            return "The cost estimate changed. Review it again. " + NoRepeat;
        var provider = _createProvider(options);
        Verify();
        var response = await EvaluateRepeatAsync(provider, evaluation.Messages, snapshot, options, token).ConfigureAwait(false);
        Verify();
        if (response == null) return "The evaluation did not return a usable response. It was not retried. " + NoRepeat;

        RoutineDraft? draft;
        try { draft = task.Proposal(response, workspace, secrets); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "The proposed task or schedule was invalid or unsupported. " + NoRepeat;
        }
        if (draft == null) return "The evaluator did not recommend repeating this task. " + NoRepeat;

        var review = new ApprovalRequest("save_routine_suggestion", "Save this suggestion for later review?",
            $"Name   {draft.Name}\nDescription   {RepeatTask.Description}\nSchedule   {draft.Schedule}\n" +
            $"Time zone   {draft.TimeZone}\nProject   {draft.Workspace}\nDelivery   Local routine inbox\n" +
            $"Recurrence   No run limit, no catch-up\n\nFull prompt\n{draft.Prompt}\n\n" +
            "This stores one private suggestion. Nothing will run until you separately review and schedule it. " +
            "Future runs use the profile's model and read-only access and may incur costs.");
        if (!await approve(review, token).WaitAsync(token).ConfigureAwait(false))
            return "Saving declined. " + NoRepeat;
        Verify();
        var suggestion = Routines.Suggest(draft.Name, RepeatTask.Description, "usage", key, draft);
        return suggestion == null ? "The suggestion inbox changed. " + NoRepeat :
            $"Saved suggestion {suggestion.Id}. Review it with /suggestions. No job was scheduled.";
    }

    private string[] RepeatSecrets(Preferences settings, string[] secrets)
    {
        var saved = Profile.Load();
        foreach (var active in new[] { settings, saved })
        {
            RequireLocalFiles(active);
            if (!active.Allows(Toolset.Routines)) throw new InvalidOperationException();
        }
        return secrets.Union(KnownSecrets(saved, null), StringComparer.Ordinal).ToArray();
    }

    // Scheduling is a separate operator action. Only canonical drafts with the original
    // project and relative sources can pass. Individual source contents are expected to change.
    internal string? RepeatTaskBlocker(RoutineSuggestion suggestion)
    {
        try
        {
            string[] secrets;
            lock (_settingsLock)
            {
                secrets = RepeatSecrets(_settings, KnownSecrets(_settings, _temporaryKey));
            }
            var task = RepeatTask.FromSuggestion(suggestion, secrets);
            if (task.Key(Profile, suggestion.Draft.Workspace!, secrets) == suggestion.DedupKey) return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        return "The original local project, file task or access settings changed. Review the files in a private chat again.";
    }
}
