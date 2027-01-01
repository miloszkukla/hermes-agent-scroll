using Hermes.Context;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application;

/// <summary>A reviewed local payload for a single send. No paths are expanded during model execution.</summary>
public sealed class ReviewedWorkspaceInput
{
    internal AgentHost Owner { get; }
    internal ProviderOptions Provider { get; }
    internal Preferences Settings { get; }
    internal string? SessionId { get; }
    internal string? Workspace { get; }
    internal string? SessionModel { get; }
    internal bool Saved { get; }
    internal AgentHost.BundleApproval? Bundle { get; init; }
    public string Message { get; }

    internal ReviewedWorkspaceInput(AgentHost owner, Preferences settings, ProviderOptions provider,
        string? id, string? workspace, string? sessionModel, string message, bool saved = false)
    {
        Owner = owner;
        Settings = settings;
        Provider = provider;
        SessionId = id;
        Workspace = workspace;
        SessionModel = sessionModel;
        Message = message;
        Saved = saved;
    }

    private int _claimed;
    internal void Claim(bool forSend = false)
    {
        if (Bundle != null && !forSend)
            throw new InvalidOperationException("Review a fresh bundle for the destination chat.");
        if (Interlocked.Exchange(ref _claimed, 1) != 0)
            throw new InvalidOperationException("Review this workspace input again before reusing it.");
    }
    public override string ToString() => "Reviewed workspace input";
}

public sealed partial class AgentHost
{
    /// <summary>Call only for typed local input, or for explicit review of an existing frozen prompt on retry.</summary>
    public async Task<ReviewedWorkspaceInput?> ReviewWorkspaceInputAsync(string? sessionId, string text,
        string? draftWorkspace, string? model, ApprovalHandler approval, CancellationToken token = default,
        string? prefix = null, bool saved = false)
    {
        token.ThrowIfCancellationRequested();
        var prior = sessionId == null ? null : Store.Get(sessionId) ?? throw new InvalidOperationException("Chat not found.");
        if (prior is { Archived: true } or { ApiManaged: true })
            throw new InvalidOperationException("Choose a private local chat for workspace references.");
        var workspace = prior == null ? draftWorkspace : prior.Workspace;
        Preferences settings;
        ProviderOptions provider;
        string[] secrets;
        lock (_settingsLock)
        {
            if (sessionId != null && ReviewProvider(sessionId).NeedsConfirmation) throw RouteChanged();
            settings = _settings;
            var selected = model ?? prior?.Model ?? settings.Model;
            if (string.IsNullOrWhiteSpace(selected)) throw new InvalidOperationException("Choose a model before sending files.");
            provider = settings.Provider(_temporaryKey, selected);
            if (selected.Any(char.IsControl) || provider.BaseUrl.Any(char.IsControl) ||
                WorkspaceReferences.HasHiddenControls(selected) || WorkspaceReferences.HasHiddenControls(provider.BaseUrl))
                throw new InvalidDataException("Review the model name and endpoint. Hidden control characters are not allowed.");
            secrets = KnownSecrets(settings, provider.ApiKey);
            _ = ClientFor(provider);
        }
        var preview = saved ? null : (await PreviewWorkspaceReferencesAsync(sessionId, text, draftWorkspace, token).ConfigureAwait(false)
            ?? throw new ArgumentException("No workspace reference was selected."));
        if (preview != null && (string.IsNullOrWhiteSpace(workspace) ||
            preview.Workspace != Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace))))
            throw new InvalidOperationException("The selected workspace changed. Review the files again.");
        if (saved && !AttachedContext.IsExpanded(text))
            throw new ArgumentException("The saved prompt has no attached context.");
        var message = prefix + (preview?.Expanded ?? text);
        if (SecretRedactor.Redact(message, secrets) != message || WorkspaceReferences.HasHiddenControls(message))
            throw new InvalidDataException("Remove sensitive values and hidden controls before sending this workspace snapshot.");
        var review = new ReviewedWorkspaceInput(this, settings, provider, sessionId, workspace,
            prior == null ? provider.Model : prior.Model, message, saved);
        string info = $"Model   {provider.Model}\nEndpoint   {provider.BaseUrl}\nProtocol   {provider.Kind}\n";
        var request = preview?.Request ?? new ApprovalRequest("workspace_references", "Send the saved workspace snapshot again?",
            "This copy comes from the earlier message. The original files have not been reread.\n\n" + text);
        var details = prefix == null ? request.Details : request.Details[..^(preview?.Expanded ?? text).Length] + message;
        if (!await approval(request with { Details = SecretRedactor.Redact(info, secrets) + details }, token).ConfigureAwait(false))
            return null;
        token.ThrowIfCancellationRequested();
        CheckWorkspaceInput(review, sessionId == null ? null : Store.Get(sessionId), provider, message);
        return review;
    }

    public (SessionInfo Session, ReviewedWorkspaceInput Input) BranchForReviewedRetry(
        string sessionId, ChatMessage prompt, ReviewedWorkspaceInput review, string? draft = null)
    {
        Pause.EnsureRunning();
        if (!review.Saved || review.SessionId != sessionId || prompt.Role != "user" ||
            prompt.Content != review.Message || StandingGoalPrompt.IsAutomatic(prompt.Content))
            throw new InvalidOperationException("Review the original message before retrying it.");
        using var lease = Claim(sessionId);
        var source = Store.Get(sessionId) ?? throw new InvalidOperationException("Chat not found.");
        CheckWorkspaceInput(review, source, review.Provider, prompt.Content);
        var selection = Store.SelectPrompt(sessionId, -1);
        if (selection.IsMixture)
            throw new InvalidOperationException("Use /moa to review this mixture question again.");
        var last = selection.Message;
        if (last.Sequence != prompt.Sequence || last.Content != prompt.Content ||
            Store.LatestUserMessage(sessionId)?.Sequence != last.Sequence ||
            !(last.Attachments ?? []).SequenceEqual(prompt.Attachments ?? []))
            throw new InvalidOperationException("The saved prompt changed. Review it again before retrying.");
        review.Claim();
        var child = Store.BranchBefore(selection, draft);
        return (child, new ReviewedWorkspaceInput(this, review.Settings, review.Provider, child.Id,
            review.Workspace, review.SessionModel, review.Message));
    }

    private void CheckWorkspaceInput(ReviewedWorkspaceInput review, SessionInfo? session, ProviderOptions provider, string text)
    {
        lock (_settingsLock)
        {
            if (!ReferenceEquals(this, review.Owner) || review.Message != text || review.Provider != provider ||
                review.SessionId != null && session?.Id != review.SessionId ||
                session != null && (session.Archived || session.ApiManaged || session.Workspace != review.Workspace ||
                    session.Model != review.SessionModel || review.SessionId == null && session.MessageCount != 0) ||
                _settings with { LastSession = review.Settings.LastSession } != review.Settings ||
                _settings.Provider(_temporaryKey, provider.Model) != review.Provider ||
                Profile.Load() with { LastSession = _persisted.LastSession } != _persisted)
                throw new InvalidOperationException("The chat, workspace or provider changed. Review the selected files again.");
        }
    }
}
