using System.Security.Cryptography;
using System.Text.Json;
using Hermes.Context;
using Hermes.Core;
using Hermes.Portal;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application;

/// <summary>A frozen, one-use operator review. Only the issuer can compare the credential fingerprint.</summary>
public sealed class ModelOptionsReview
{
    private int _taken;

    internal ModelOptionsReview(object issuer, LiveBoundary? chat, long revision, string? workspace, string prior,
        string model, bool update, string? effort, string details, bool confirm, byte[] binding, DateTimeOffset opened)
    {
        Issuer = issuer;
        Chat = chat;
        Revision = revision;
        Workspace = workspace;
        Prior = prior;
        Model = model;
        Update = update;
        Effort = effort;
        Details = details;
        NeedsConfirmation = confirm;
        Binding = binding;
        Opened = opened;
    }

    internal object Issuer { get; }
    internal LiveBoundary? Chat { get; }
    internal long Revision { get; }
    internal string? Workspace { get; }
    internal string Prior { get; }
    internal bool Update { get; }
    internal byte[] Binding { get; }
    internal DateTimeOffset Opened { get; }
    internal bool Take() => Interlocked.Exchange(ref _taken, 1) == 0;
    public string Model { get; }
    public string? Effort { get; }
    public string Details { get; }
    public bool NeedsConfirmation { get; }
}

/// <summary>Applies exclusively to direct, attended text in the reviewed private composer.</summary>
public sealed class ReasoningSelection
{
    internal ReasoningSelection(ModelOptionsReview review, LiveBoundary? chat)
    {
        Review = review;
        Bound = chat;
    }

    internal ModelOptionsReview Review { get; }
    internal LiveBoundary? Bound { get; set; }
    public string? SessionId => Bound?.SessionId;
    public string Effort => Review.Effort!;
    public string Model => Review.Model;
}

public sealed record SelectedModelOptions(SessionInfo? Session, string Model, ReasoningSelection? Reasoning);

public sealed partial class AgentHost
{
    private readonly object _modelIssuer = new();
    private readonly byte[] _modelSecret = RandomNumberGenerator.GetBytes(32);

    private static InvalidOperationException ModelChanged() => new(
        "The private chat, queue, provider, credentials or model settings changed. Review the model and reasoning again.");

    public ModelOptionsReview ReviewModelOptions(string? sessionId, string? currentModel, string? workspace,
        ModelOptionsCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Status || command.Pick || command.Reasoning && command.Reset)
            throw new ArgumentException("Choose a model or effort before reviewing it.");
        lock (_settingsLock)
        {
            LiveBoundary? chat = null;
            long revision = 0;
            if (sessionId != null)
            {
                (chat, revision) = Store.ReviewModel(sessionId);
                if (ChatInUse(sessionId) || chat.Queued || chat.Automatic || chat.Workspace != workspace)
                    throw ModelChanged();
            }
            string prior = chat?.Model ?? currentModel ?? _settings.Model;
            string model = command.Reset ? DefaultSessionModel() : command.Model ?? currentModel ?? prior;
            ModelOptionsCommand.ValidateId(model);
            bool destination = chat != null && chat.Route != RouteFor(_settings);
            bool stale = chat != null && currentModel != null && prior != currentModel;
            if (command.Reasoning && (destination || stale || model != prior)) throw ModelChanged();
            if (command.Effort != null) Pause.EnsureRunning();
            var provider = OptionsProvider(model);
            var (rates, more) = UsagePricing.ModelRates(Profile, prior, model);
            var endpoint = HttpChatProvider.GenerationEndpoint(provider);
            string configured = string.IsNullOrEmpty(provider.ReasoningEffort) ? "provider default" :
                ModelOptionsCommand.IsLevel(provider.ReasoningEffort) ? provider.ReasoningEffort : "configured value";
            string behavior = "Configured reasoning   " + configured;
            if (command.Effort is { } level)
            {
                if (provider.ApiKey == null && NousPortal.IsInferenceEndpoint(provider.BaseUrl))
                    throw new InvalidOperationException("The selected sign-in route does not support session reasoning.");
                var wire = ProviderReasoning.Describe(provider with { ReasoningEffort = level }) ??
                    throw new InvalidOperationException("This reasoning level is unavailable for the selected protocol, model or output limit.");
                behavior += $"\nDirect messages   {level}   ({wire})\n\n" +
                    "Applies only to ordinary text you send in this private chat, including tool rounds. " +
                    "Queued messages, files, background work and other clients keep their usual settings. " +
                    "No service tier, fallback or automatic retry.\nUse /reasoning reset to clear the choice.";
            }
            string warning = "";
            if (destination)
            {
                string previous = Uri.TryCreate(chat?.Route?.Origin, UriKind.Absolute, out var address) &&
                    address.Scheme is "http" or "https" && address.UserInfo.Length == 0
                    ? address.GetLeftPart(UriPartial.Authority) : "Unknown or local";
                warning = $"\n\nPrevious provider   {previous}\nFuture messages can share this chat’s history, files and tool results with the new provider.";
            }
            string credential = _temporaryKey != null ? "Temporary key" : _settings.KeyVariable.Length != 0
                ? "Environment variable " + _settings.KeyVariable : provider.ApiKey == null && NousPortal.IsInferenceEndpoint(provider.BaseUrl)
                    ? "Portal sign-in" : "No key";
            string details = $"Profile   {Profile.Name}\nChat   {sessionId ?? "New private chat"}\n" +
                $"Protocol   {provider.Kind}\nEndpoint   {endpoint.AbsoluteUri}\nCredential   {credential}\nModel   {model}\n" +
                $"Output limit   {provider.MaxOutputTokens} tokens\n{behavior}\n\n{rates}\n" +
                "Costs may change. The provider sets the actual charges and can reject a request." +
                warning + (command.Reasoning ? "" : "\nThis sets the model for this conversation and clears any prior speed and reasoning choices.");
            if (WorkspaceReferences.HasHiddenControls(details) || SecretRedactor.Redact(details, BundleSecrets()) != details)
                throw new InvalidDataException("A sensitive value cannot be displayed safely. Review the model and provider settings.");
            return new(_modelIssuer, chat, revision, workspace, prior, model, !command.Reasoning, command.Effort, details,
                destination || stale || more || command.Reset || command.Effort != null || !string.IsNullOrEmpty(provider.ReasoningEffort),
                OptionsBinding(provider, rates), SpeedClock.GetUtcNow());
        }
    }

    private string DefaultSessionModel()
    {
        if (!SameEndpoint(_settings, _persisted))
            throw new InvalidOperationException("The configured default belongs to a different provider. Choose a model on this provider.");
        if (string.IsNullOrWhiteSpace(_persisted.Model))
            throw new InvalidOperationException("This profile has no configured default model.");
        return _persisted.Model;
    }

    private ProviderOptions OptionsProvider(string model)
    {
        if (_apiPin != null || _localChat != null || Profile.Load() with { LastSession = _persisted.LastSession } != _persisted)
            throw ModelChanged();
        return _settings.Provider(_temporaryKey, model);
    }

    private byte[] OptionsBinding(ProviderOptions provider, string rates)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { Settings = _settings with { LastSession = null },
            provider.ApiKey, provider.Model, rates });
        try { return HMACSHA256.HashData(_modelSecret, bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void CheckOptions(ModelOptionsReview review, ProviderOptions? primary = null)
    {
        var current = OptionsProvider(review.Model);
        string rates = UsagePricing.ModelRates(Profile, review.Prior, review.Model).Rates;
        if (review.Issuer != _modelIssuer || primary != null && current != primary ||
            !CryptographicOperations.FixedTimeEquals(OptionsBinding(current, rates), review.Binding))
            throw ModelChanged();
    }

    public SelectedModelOptions ConfirmModelOptions(ModelOptionsReview review, bool confirmed = false)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (review.Issuer != _modelIssuer || !review.Take() || review.NeedsConfirmation && !confirmed)
            throw ModelChanged();
        using var lease = review.Chat == null ? null : Claim(review.Chat.SessionId);
        lock (_settingsLock)
        {
            if (review.Effort != null) Pause.EnsureRunning();
            if (SpeedClock.GetUtcNow() - review.Opened > TimeSpan.FromMinutes(5)) throw ModelChanged();
            CheckOptions(review);
            var chat = review.Chat;
            SessionInfo? session = null;
            if (chat != null)
            {
                if (Store.ReviewModel(chat.SessionId) != (chat, review.Revision)) throw ModelChanged();
                session = Store.Get(chat.SessionId) ?? throw ModelChanged();
                if (review.Update)
                {
                    var route = RouteFor(_settings);
                    session = Store.ChangeDestination(chat.SessionId, chat.Route, chat.Model, session.MessageCount,
                        route, review.Model, review.Revision);
                    chat = chat with { Model = session.Model, Route = route };
                }
            }
            return new(session, review.Model, review.Effort == null ? null : new ReasoningSelection(review, chat));
        }
    }

    // Only the explicit composer creation path can attach a fresh selection to a new chat.
    private SessionInfo CreateReasoningChat(string? title, string? workspace, string? model, ReasoningSelection selection)
    {
        lock (_settingsLock)
        {
            var review = selection.Review;
            if (selection.Bound != null || workspace != review.Workspace || (model ?? _settings.Model) != review.Model)
                throw ModelChanged();
            CheckOptions(review);
            var row = Store.CreateBound(title, workspace, review.Model, RouteFor(_settings), interactive: true);
            var bound = Store.ReadLiveBoundary(row.Id);
            if (bound.Model != review.Model || bound.Workspace != review.Workspace || bound.Route != RouteFor(_settings) ||
                bound.Queued || bound.Automatic || bound.LastSequence != 0) throw ModelChanged();
            selection.Bound = bound;
            return row;
        }
    }

    private sealed record ReasoningTurn(ReasoningSelection Selection, LiveBoundary Boundary);

    private ReasoningTurn BeginReasoningTurn(string sessionId, string text, TurnCallbacks callbacks,
        IReadOnlyList<ChatAttachment>? attachments, bool unattended, AccessMode? accessOverride, bool workspaceOnly,
        string? modelOverride, string? expectedWorkspace, QueueClaim? queued, ProviderOptions? expectedProvider, LiveGrant? live)
    {
        var selection = callbacks.Reasoning!;
        if (live != null || unattended || workspaceOnly || expectedWorkspace != null || accessOverride != null ||
            modelOverride != null && modelOverride != selection.Model || expectedProvider != null || queued != null ||
            callbacks.MessagingStyle || callbacks.WorkerScope != null || callbacks.Approve == null || callbacks.Fast != null ||
            callbacks.WorkspaceInput != null || attachments is { Count: > 0 } || text.AsSpan().TrimStart().StartsWith("/") ||
            AttachedContext.IsExpanded(text) || WorkspaceReferences.HasReferences(text))
            throw new InvalidOperationException("Use session reasoning only for direct private text. Use /reasoning reset first.");
        if (selection.Bound is not { } bound || bound.SessionId != sessionId) throw ModelChanged();
        var chat = Store.ReadLiveBoundary(sessionId);
        if (chat.Queued || chat.Automatic || !SameModelChat(bound, chat)) throw ModelChanged();
        lock (_settingsLock) CheckOptions(selection.Review);
        return new(selection, chat);
    }

    private static bool SameModelChat(LiveBoundary previous, LiveBoundary current) =>
        current.CreatedAt == previous.CreatedAt && current.Model == previous.Model &&
        current.Route == previous.Route && current.Workspace == previous.Workspace;

    private void CheckReasoningTurn(ReasoningTurn turn, ProviderOptions primary, bool beforeCommit)
    {
        lock (_settingsLock)
        {
            var current = Store.ReadLiveBoundary(turn.Boundary.SessionId);
            if (beforeCommit && current != turn.Boundary || current.Automatic || !SameModelChat(turn.Boundary, current))
                throw ModelChanged();
            CheckOptions(turn.Selection.Review, primary);
        }
    }
}
