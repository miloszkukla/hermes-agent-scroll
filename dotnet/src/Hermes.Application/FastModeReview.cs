using Hermes.Context;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Application;

public static class FastCommand
{
    public const string Usage = "Use /fast normal, fast, auto, cold, ultrafast or status. Global changes are unavailable.";

    public static FastMode? Parse(string argument)
    {
        if (argument.Any(char.IsControl)) throw new ArgumentException(Usage);
        return argument.Trim().ToLowerInvariant() switch
        {
            "" or "status" => null,
            "off" or "normal" or "standard" or "none" or "default" => FastMode.Normal,
            "on" or "fast" or "priority" => FastMode.Fast,
            "auto" => FastMode.Auto,
            "cold" => FastMode.Cold,
            "ultra" or "ultrafast" => FastMode.Ultrafast,
            _ => throw new ArgumentException(Usage)
        };
    }

    public static string Word(FastMode mode) => mode switch
    {
        FastMode.Normal => "normal",
        FastMode.Fast => "fast",
        FastMode.Auto => "auto",
        FastMode.Cold => "cold",
        FastMode.Ultrafast => "ultrafast",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
}

/// <summary>One local price review. No fallback route, account change or implicit repeat confirmation.</summary>
public sealed class FastModeReview
{
    private int _consumed;

    internal FastModeReview(AgentHost host, Preferences settings, ProviderOptions provider, LiveBoundary? chat,
        FastMode mode, string details, string summary, DateTimeOffset opened)
    {
        Host = host;
        Settings = settings;
        Provider = provider;
        Chat = chat;
        Mode = mode;
        Details = details;
        Summary = summary;
        Opened = opened;
    }

    internal AgentHost Host { get; }
    internal Preferences Settings { get; }
    internal ProviderOptions Provider { get; }
    internal LiveBoundary? Chat { get; }
    internal DateTimeOffset Opened { get; }
    internal string Summary { get; }
    internal bool Take() => Interlocked.Exchange(ref _consumed, 1) == 0;
    public FastMode Mode { get; }
    public string Details { get; }
    public override string ToString() => "Private service-tier review";
}

/// <summary>Ephemeral permission for this client and conversation only. No secret is serialized.</summary>
public sealed class FastSelection
{
    internal FastSelection(FastModeReview review)
    {
        Review = review;
        Bound = review.Chat;
    }

    internal FastModeReview Review { get; }
    internal LiveBoundary? Bound { get; set; }
    public string? SessionId => Bound?.SessionId;
    public string Summary => Review.Summary;
    public FastMode Mode => Review.Mode;
    public override string ToString() => "Private service-tier selection";
}

public sealed partial class AgentHost
{
    internal TimeProvider SpeedClock { get; init; } = TimeProvider.System;

    private static InvalidOperationException FastChanged() =>
        new("The conversation, model, credentials or service tier changed. Use /fast to review the choice again.");

    public FastModeReview ReviewFastMode(string? sessionId, string? model, FastMode mode)
    {
        if (mode == FastMode.Normal || !Enum.IsDefined(mode))
            throw new ArgumentException(FastCommand.Usage);
        Pause.EnsureRunning();
        lock (_settingsLock)
        {
            var opened = SpeedClock.GetUtcNow();
            var chat = sessionId == null ? null : Store.ReadLiveBoundary(sessionId);
            if (chat != null && ChatInUse(chat.SessionId))
                throw new InvalidOperationException("Wait for the other client to finish before changing the service tier.");
            var id = model ?? chat?.Model ?? _settings.Model;
            var options = FastRoute(chat, id);
            if (!FastModeWindow.Supports(options, mode))
                throw new InvalidOperationException("This service tier is unavailable for the selected provider, protocol or model. No request was made.");
            string behavior = mode switch
            {
                FastMode.Auto => "Request fast processing for the first 60 seconds of each direct turn.",
                FastMode.Cold => "Request fast processing for the first 60 seconds of the first turn in an empty chat. " +
                    "A chat with earlier messages uses normal processing.",
                FastMode.Ultrafast => "Request the ultrafast tier on each generation, including tool rounds.",
                _ => "Request fast processing on each generation, including tool rounds."
            };
            var endpoint = HttpChatProvider.GenerationEndpoint(options);
            string tier = FastCommand.Word(mode);
            string summary = $"{tier} · {id} · {endpoint.Host}";
            string details = $"Profile   {Profile.Name}\nChat   {sessionId ?? "New private chat"}\n" +
                $"Protocol   {options.Kind}\nEndpoint   {endpoint.AbsoluteUri}\nModel   {id}\nMode   {tier}\n\n" +
                behavior + "\n\nThis can increase your provider charges. The service may reject the request or report a " +
                "different tier. The ordinary rate card does not price fast processing. Tools and approval waits use " +
                "time in a 60-second window.\n\nApplies to direct text in this conversation, including tool rounds " +
                "and steering during a reply. No automatic retry " +
                "or provider fallback. Other work keeps its normal settings. Use /fast off to clear this choice.";
            if (WorkspaceReferences.HasHiddenControls(details) || SecretRedactor.Redact(details, BundleSecrets()) != details ||
                SecretRedactor.Redact(summary, BundleSecrets()) != summary)
                throw new InvalidDataException("A sensitive value cannot be displayed safely. Review the model and profile names.");
            return new(this, _settings, options, chat, mode, details, summary, opened);
        }
    }

    private ProviderOptions FastRoute(LiveBoundary? chat, string model)
    {
        if (_apiPin != null || _localChat != null || string.IsNullOrWhiteSpace(model) || model.Length > 512 ||
            model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_' or ':' or '/')) ||
            chat != null && (chat.Queued || chat.Automatic || chat.Route != RouteFor(_settings) ||
                model != (chat.Model ?? _settings.Model)) ||
            Profile.Load() with { LastSession = _persisted.LastSession } != _persisted)
            throw FastChanged();
        return _settings.Provider(_temporaryKey, model);
    }

    private void VerifyFastRoute(FastModeReview review, LiveBoundary? chat)
    {
        if (review.Host != this || _settings with { LastSession = review.Settings.LastSession } != review.Settings ||
            FastRoute(chat, review.Provider.Model) != review.Provider ||
            !FastModeWindow.Supports(review.Provider, review.Mode))
            throw FastChanged();
    }

    public FastSelection ConfirmFastMode(FastModeReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (review.Host != this || !review.Take()) throw FastChanged();
        Pause.EnsureRunning();
        lock (_settingsLock)
        {
            if (SpeedClock.GetUtcNow() - review.Opened > TimeSpan.FromMinutes(5) ||
                review.Chat is { } chat && (ChatInUse(chat.SessionId) || Store.ReadLiveBoundary(chat.SessionId) != chat))
                throw FastChanged();
            VerifyFastRoute(review, review.Chat);
            return new(review);
        }
    }

    private sealed record FastTurn(FastSelection Selection, LiveBoundary Boundary, FastModeWindow Window);

    private FastTurn BeginFastTurn(string sessionId, string text, TurnCallbacks callbacks,
        IReadOnlyList<ChatAttachment>? attachments, bool unattended, AccessMode? accessOverride, bool workspaceOnly,
        string? modelOverride, string? expectedWorkspace, QueueClaim? queued, ProviderOptions? expectedProvider, LiveGrant? live)
    {
        var selection = callbacks.Fast!;
        var review = selection.Review;
        if (review.Host != this || live != null || unattended || workspaceOnly || expectedWorkspace != null ||
            accessOverride != null || modelOverride != null && modelOverride != review.Provider.Model ||
            expectedProvider != null || queued != null || callbacks.MessagingStyle || callbacks.WorkerScope != null ||
            callbacks.Approve == null || callbacks.WorkspaceInput != null || attachments is { Count: > 0 } ||
            text.AsSpan().TrimStart().StartsWith("/") || AttachedContext.IsExpanded(text) || WorkspaceReferences.HasReferences(text))
            throw new InvalidOperationException("This service tier requires direct text in the reviewed private chat. Use /fast off first.");
        Pause.EnsureRunning();
        lock (_settingsLock)
        {
            var chat = Store.ReadLiveBoundary(sessionId);
            if (selection.Bound is { } bound)
            {
                if (bound.SessionId != sessionId || chat.CreatedAt != bound.CreatedAt || chat.Workspace != bound.Workspace ||
                    chat.Route != bound.Route || chat.Model != bound.Model)
                    throw FastChanged();
            }
            else if (chat.LastSequence != 0 || chat.CreatedAt < review.Opened || Store.Get(sessionId)?.ParentId != null)
                throw FastChanged();
            VerifyFastRoute(review, chat);
            selection.Bound = chat;
            var window = new FastModeWindow(review.Mode, review.Mode == FastMode.Cold && Store.HasFastHistory(sessionId), SpeedClock)
            {
                BeforeDispatch = () => CheckFastTurn(selection, chat, beforeCommit: false)
            };
            return new(selection, chat, window);
        }
    }

    private void CheckFastTurn(FastSelection selection, LiveBoundary chat, bool beforeCommit)
    {
        lock (_settingsLock)
        {
            var current = Store.ReadLiveBoundary(chat.SessionId);
            if (beforeCommit && current != chat || current.CreatedAt != chat.CreatedAt ||
                current.Workspace != chat.Workspace || current.Route != chat.Route || current.Model != chat.Model)
                throw FastChanged();
            // The owner can accept follow-up input while the turn runs. Those queued turns never inherit speed.
            VerifyFastRoute(selection.Review, beforeCommit ? current : chat);
        }
    }
}
