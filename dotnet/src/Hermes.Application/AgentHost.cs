using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Hermes.A2A;
using Hermes.Board;
using Hermes.Context;
using Hermes.Core;
using Hermes.History;
using Hermes.Images;
using Hermes.Learning;
using Hermes.Routines;
using Hermes.Mcp;
using Hermes.Portal;
using Hermes.Runtime;
using Hermes.Starmap;
using Hermes.Storage;
using Hermes.Tools;
using Hermes.Web;

namespace Hermes.Application;

public sealed record Question(string Text, IReadOnlyList<string> Choices, bool Multiple);

public sealed record TurnCallbacks(
    Action<ChatMessage>? Committed = null,
    Action<string>? Delta = null,
    ApprovalHandler? Approve = null,
    Func<Question, CancellationToken, Task<string?>>? Ask = null,
    Action<TokenUsage>? Usage = null,
    Action<string>? Warning = null,
    TurnSteering? Steering = null,
    string? Personality = null)
{
    internal bool MessagingStyle { get; init; }
    internal BrowserConnection? Browser { get; init; }
    internal RecalledInput? RecalledInput { get; init; }
    internal ApprovalHandler? ReviewSnapshot { get; init; }
    internal bool AllowDelegation { get; init; }
    internal object? WorkerScope { get; init; }
    internal Action<DelegatedWorker>? WorkerChanged { get; init; }
    public bool OfferFallbacks { get; init; }
    public ReplySelection? Reply { get; init; }
    public ReviewedWorkspaceInput? WorkspaceInput { get; init; }
    public LiveReplyShare? LiveReply { get; init; }
    public FastSelection? Fast { get; init; }
    public ReasoningSelection? Reasoning { get; init; }
    public Func<DesktopRequest, CancellationToken, Task<ToolResult>>? Desktop { get; init; }
}

/// <summary>One profile shared by native interactive, scheduled and API turns.</summary>
public sealed partial class AgentHost : IDisposable
{
    private readonly ConcurrentDictionary<string, SessionTools> _sessions = new();
    private readonly Func<ProviderOptions, IChatProvider> _createProvider;
    private readonly HttpClient _client = HttpChatProvider.CreateClient();
    private readonly Lock _settingsLock = new();
    private readonly LearningReviewer _reviewer;
    private string? _temporaryKey;
    private Preferences _settings;
    private Preferences _persisted;

    public Profile Profile { get; }
    public DispatchPause Pause { get; }
    public SessionStore Store { get; }
    public BoardStore Board { get; }
    public RoutineScheduler Routines { get; }
    public WorkspaceTools Library { get; }
    public SkillCurator Curator { get; }
    public GitWorktrees Worktrees { get; }
    public ImageGenerator Images { get; }
    public IReportChannels Reports { get; }
    public BusyInputSettings BusyInput { get; }
    public NousPortal Portal { get; }
    public Preferences Settings { get { lock (_settingsLock) return _settings; } }

    public AgentHost(Profile profile, Func<ProviderOptions, IChatProvider>? createProvider = null,
        IReportChannels? reports = null, NousPortal? portal = null)
    {
        using var registration = RetentionLease.Register(profile.Home);
        Profile = profile;
        BusyInput = new BusyInputSettings(profile);
        Pause = new DispatchPause(profile);
        Reports = reports ?? new ReportChannels();
        Portal = portal ?? new NousPortal();
        _persisted = _settings = profile.Load();
        _createProvider = createProvider ?? (options => new HttpChatProvider(_client, options));
        Store = new SessionStore(profile.SessionsPath, profile.Name);
        Store.BeforeDraftWrite = _ => RetentionLease.Draft(profile.Home);
        _reviewer = new LearningReviewer(profile.Home, store: Store) { CreateInbox = CreateWriteInbox };
        Board = new BoardStore(profile.Home);
        Routines = new RoutineScheduler(profile.RoutinesPath, RunRoutineAsync)
        {
            CatchUpMissed = _settings.CatchUpMissed, CanStartRun = () => !Pause.IsPaused
        };
        Library = new WorkspaceTools(profile.Home, null);
        Bundles = new SkillBundleCatalog(profile.Home, ReservedBundleCommands, BundleSecrets);
        Curator = new SkillCurator(profile.Home, BundleSecrets);
        Mixtures = new MixtureSettings(profile, BundleSecrets);
        Worktrees = new GitWorktrees(profile.Home, BundleSecrets, CanPublishWorktree);
        Images = new ImageGenerator(profile.Home);
        Retention = new SessionRetention(this, registration.Attach());
    }

    private bool CanPublishWorktree()
    {
        lock (_settingsLock)
        {
            var saved = Profile.Load();
            return _settings.Access == AccessMode.Ask && saved.Access == AccessMode.Ask &&
                _settings.Allows(Toolset.Files) && saved.Allows(Toolset.Files) && !Pause.IsPaused;
        }
    }

    public void Configure(Preferences settings, string? temporaryKey = null)
    {
        lock (_settingsLock)
        {
            CheckApiSettings(settings, temporaryKey);
            _persisted = Profile.Save(settings, _persisted);
            ConfigureTemporary(_persisted, temporaryKey);
        }
    }

    public void RememberSession(string? sessionId)
    {
        lock (_settingsLock)
        {
            Profile.Remember(sessionId, saved =>
                Store.VisitArchived(sessionId, _persisted.LastSession, saved, Retention.Clock.GetUtcNow()));
            _persisted = _persisted with { LastSession = sessionId };
            _settings = _settings with { LastSession = sessionId };
        }
    }

    public void ConfigureTemporary(Preferences settings, string? temporaryKey = null)
    {
        settings.Validate();
        lock (_settingsLock)
        {
            CheckApiSettings(settings, temporaryKey);
            if (!SameEndpoint(_settings, settings) || temporaryKey != null)
                _temporaryKey = string.IsNullOrEmpty(temporaryKey) ? null : temporaryKey;
            if (settings.Access != _settings.Access || settings.Docker != _settings.Docker || settings.Ssh != _settings.Ssh ||
                settings.DisabledToolsets != _settings.DisabledToolsets)
                foreach (var id in _sessions.Keys) ForgetTools(id);
            _settings = settings;
            Routines.CatchUpMissed = settings.CatchUpMissed;
        }
    }

    private static bool SameEndpoint(Preferences a, Preferences b) =>
        a.BaseUrl == b.BaseUrl && a.Protocol == b.Protocol && a.KeyVariable == b.KeyVariable;

    // The device grant is carried only by the portal's origin-locked HTTP handler.
    // Never pass it through ProviderOptions or copy it to a child route.
    private HttpClient ClientFor(ProviderOptions options)
    {
        if (options.ApiKey != null || !NousPortal.IsInferenceEndpoint(options.BaseUrl)) return _client;
        if (options.Kind != ProviderKind.ChatCompletions)
            throw new InvalidOperationException("Nous Portal requires the Chat Completions protocol.");
        if (!Portal.IsSignedIn)
            throw new InvalidOperationException("Sign in to Nous Portal in Settings or use --portal in the CLI. You can also configure a Nous API key.");
        return Portal.InferenceClient;
    }

    public Task<IReadOnlyList<string>> ModelsAsync(Preferences settings, string? temporaryKey = null, CancellationToken token = default)
    {
        ProviderOptions options;
        lock (_settingsLock)
        {
            temporaryKey ??= SameEndpoint(_settings, settings) ? _temporaryKey : null;
            options = settings.Provider(string.IsNullOrEmpty(temporaryKey) ? null : temporaryKey, "list");
        }
        return new HttpChatProvider(ClientFor(options), options).ListModelsAsync(token);
    }

    public SessionInfo CreateChat(string? title = null, string? workspace = null, string? model = null)
    {
        var settings = Settings;
        return Store.CreateBound(title, workspace, model ?? settings.Model, RouteFor(settings));
    }

    /// <summary>Start a new private chat from an attended local composer.</summary>
    public SessionInfo CreateInteractiveChat(string? title = null, string? workspace = null, string? model = null,
        ReasoningSelection? reasoning = null)
    {
        if (reasoning != null) return CreateReasoningChat(title, workspace, model, reasoning);
        var settings = Settings;
        return Store.CreateBound(title, workspace, model ?? settings.Model, RouteFor(settings), interactive: true);
    }

    /// <summary>Preview an interactive turn's tools locally. MCP discovery requires separate consent.</summary>
    public async Task<IReadOnlyList<ToolDefinition>> DescribeToolsAsync(string? workspace, CancellationToken token = default,
        bool canUseDesktop = false)
    {
        token.ThrowIfCancellationRequested();
        Preferences settings;
        string[] secrets;
        lock (_settingsLock)
        {
            settings = _settings;
            if (settings.Access == AccessMode.Chat) return [];
            secrets = KnownSecrets(settings, _temporaryKey);
        }
        return await DescribeForContextAsync(workspace, settings, settings.Access, secrets,
            workspaceOnly: false, canUseDesktop, token).ConfigureAwait(false);
    }

    /// <summary>Operator search works offline, including when a configured provider is not available.</summary>
    public ToolResult Recall(System.Text.Json.JsonElement arguments, CancellationToken token = default)
    {
        string[] secrets;
        lock (_settingsLock) secrets = KnownSecrets(_settings, _temporaryKey);
        return SessionSearch.Execute(Store, "", arguments, secrets, token);
    }

    public StarmapGraph Journey(bool includeMemory = false, CancellationToken token = default)
    {
        string[] secrets;
        lock (_settingsLock) secrets = KnownSecrets(_settings, _temporaryKey);
        return LearningGraph.Build(Profile.Home, includeMemory, secrets, token);
    }

    /// <summary>Mask configured credentials before displaying or forwarding operator text.</summary>
    public string RedactCredentials(string text)
    {
        string[] secrets;
        lock (_settingsLock) secrets = KnownSecrets(_settings, _temporaryKey);
        return SecretRedactor.Redact(text, secrets);
    }

    private static string[] KnownSecrets(Preferences settings, string? activeKey)
    {
        string?[] names = [settings.KeyVariable, settings.Subagents?.KeyVariable, settings.Speech?.KeyVariable,
            settings.Transcription?.KeyVariable, settings.Images?.KeyVariable,
            .. settings.Fallbacks?.Routes().Select(route => route.KeyVariable) ?? []];
        return names.Where(name => !string.IsNullOrEmpty(name)).Select(name => Environment.GetEnvironmentVariable(name!))
            .Append(activeKey).OfType<string>().Where(value => value.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
    }

    public static string TitleFrom(string text)
    {
        string title = Regex.Replace(AttachedContext.Original(text).Trim(), @"\s+", " ");
        if (title.Length == 0) return "New chat";
        return title.Length <= 80 ? title : title[..(char.IsHighSurrogate(title[78]) ? 78 : 79)] + "…";
    }

    public void ValidateModel(string? model)
    {
        lock (_settingsLock)
            ClientFor(_settings.Provider(_temporaryKey, model));
    }

    /// <summary>Validate a proposed setup locally, without saving it or making an inference request.</summary>
    public void ValidateSetup(Preferences candidate, string? temporaryKey)
    {
        if (string.IsNullOrWhiteSpace(candidate.Model) || candidate.Model.Any(char.IsControl) || candidate.Model.Length > 512)
            throw new ArgumentException("Choose a model from the list or enter its ID.");
        lock (_settingsLock)
        {
            temporaryKey ??= SameEndpoint(_settings, candidate) ? _temporaryKey : null;
            ClientFor(candidate.Provider(string.IsNullOrEmpty(temporaryKey) ? null : temporaryKey));
        }
    }

    private IChatProvider Provider(string? requestedModel, out Preferences settings, out string[] secrets) =>
        Provider(requestedModel, out settings, out secrets, out _);

    private IChatProvider Provider(string? requestedModel, out Preferences settings, out string[] secrets,
        out ProviderOptions options, SessionInfo? session = null, ReplySelection? quote = null)
    {
        lock (_settingsLock)
        {
            if (session != null) CheckDestination(session);
            settings = _settings;
            var model = string.IsNullOrWhiteSpace(requestedModel) ? settings.Model : requestedModel;
            if (string.IsNullOrWhiteSpace(model))
                throw new InvalidOperationException("Choose a model in Settings before sending.");
            options = settings.Provider(_temporaryKey, model);
            secrets = KnownSecrets(settings, options.ApiKey);
            _apiPin?.CheckSecrets(secrets);
            var wire = quote == null ? options : ReplyProviderForTurn(quote, options);
            var client = ClientFor(wire);
            return client == _client ? _createProvider(wire) : new HttpChatProvider(client, wire);
        }
    }

    // FileShare.None provides a process lifetime lease. Never unlink the path while another
    // process could be opening it, or two owners could lock different inodes for the same chat.
    private string LeasePath(string id) => LeasePath(Profile.Home, id);

    private static string LeasePath(string home, string id) =>
        Path.Combine(home, "leases", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))));

    /// <summary>An advisory status for local views. Mutations still require their own exclusive claim.</summary>
    public bool ChatInUse(string id)
    {
        var path = LeasePath(id);
        if (!File.Exists(path)) return false;
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) { return true; }
    }

    private FileStream Claim(string id, bool arming = false)
    {
        var lease = Claim(Profile.Home, id);
        if (!arming) DisarmLiveReply(id);
        return lease;
    }

    private static FileStream Claim(string home, string id)
    {
        var path = LeasePath(home, id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        FileStream lease;
        try { lease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
        catch (IOException ex) { throw new IOException("This chat is busy or its turn lease is unavailable.", ex); }
        return lease;
    }

    public void DeleteChat(string sessionId)
    {
        using var lease = Claim(sessionId);
        Store.Delete(sessionId);
        RevokeSideJobs(sessionId);
        ForgetTools(sessionId);
    }

    public void ArchiveChat(string sessionId, bool archived) => ArchiveChat(sessionId, archived, false);

    /// <summary>Record the operator's explicit local archive or restore action.</summary>
    public void ArchiveInteractiveChat(string sessionId, bool archived) => ArchiveChat(sessionId, archived, true);

    private void ArchiveChat(string sessionId, bool archived, bool interactive)
    {
        using var lease = Claim(sessionId);
        if (interactive) Store.ArchiveInteractive(sessionId, archived);
        else Store.Archive(sessionId, archived);
        if (archived)
        {
            RevokeSideJobs(sessionId);
            ForgetTools(sessionId);
        }
    }

    public void ReleaseChat(string sessionId)
    {
        using var lease = Claim(sessionId);
        ForgetTools(sessionId);
    }

    public IReadOnlyList<WorkspaceCheckpoint> Checkpoints(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var state) ? state.Tools.Checkpoints : [];

    public SessionPlan? SavedPlan(string sessionId) =>
        Store.LatestToolSnapshot<SessionPlan>(sessionId, "todos", SessionPlan.FromReceipt);

    public ChatActivity Activity(string sessionId)
    {
        var plan = SavedPlan(sessionId)?.Items ?? [];
        return new(plan, _sessions.TryGetValue(sessionId, out var state) ? state.Tools.Activity().Processes : []);
    }

    private WorkspaceTools ActiveTools(string sessionId) => _sessions.TryGetValue(sessionId, out var state)
        ? state.Tools : throw new KeyNotFoundException("No processes are available for this conversation.");

    public (string Text, bool Truncated) ProcessOutput(string sessionId, string jobId) =>
        ActiveTools(sessionId).ProcessOutput(jobId);

    public Task StopProcessAsync(string sessionId, string jobId, CancellationToken token) =>
        ActiveTools(sessionId).StopProcessAsync(jobId, token);

    public async Task<ToolResult> RestoreAsync(string sessionId, string checkpointId,
        ApprovalHandler approve, CancellationToken token = default)
    {
        using var lease = Claim(sessionId);
        var chat = Store.Get(sessionId);
        if (chat == null || chat.Archived || !_sessions.TryGetValue(sessionId, out var state) ||
            state.Mode != AccessMode.Ask || chat.Workspace != state.Workspace)
            return new("This conversation has no available checkpoints.", true);
        return await state.Tools.RestoreAsync(checkpointId, approve, token).ConfigureAwait(false);
    }

    public async Task<ChatMessage> SendAsync(
        string sessionId,
        string text,
        TurnCallbacks? callbacks = null,
        IReadOnlyList<ChatAttachment>? attachments = null,
        CancellationToken cancellationToken = default,
        bool unattended = false,
        AccessMode? accessOverride = null,
        bool workspaceOnly = false,
        string? modelOverride = null,
        string? expectedWorkspace = null,
        Preferences? expectedSettings = null,
        QueueClaim? queued = null)
    {
        if (callbacks?.Reply != null && (callbacks.LiveReply != null || callbacks.Browser != null))
            throw ReplyChanged();
        if (callbacks?.RecalledInput != null && (callbacks.LiveReply != null || callbacks.Browser != null))
            throw new InvalidOperationException("Send recalled text alone in its private chat.");
        if (callbacks?.Browser is { } browser)
        {
            using var steering = callbacks.Steering;
            Pause.EnsureRunning();
            if (unattended || workspaceOnly || queued != null || expectedWorkspace != null || accessOverride != null ||
                callbacks.LiveReply != null || callbacks.Fast != null || callbacks.Reasoning != null || callbacks.WorkspaceInput != null ||
                callbacks.MessagingStyle || callbacks.AllowDelegation || callbacks.WorkerScope != null ||
                callbacks.Approve == null || callbacks.ReviewSnapshot == null || attachments is { Count: > 0 } ||
                modelOverride != null && modelOverride != browser.Model || text.AsSpan().TrimStart().StartsWith("/") ||
                AttachedContext.IsExpanded(text) || WorkspaceReferences.HasReferences(text))
                throw new InvalidOperationException("The public reader requires a direct private text message. Use /browser disconnect first.");
            using var lease = Claim(sessionId);
            BindBrowser(browser, sessionId);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, browser.ClosedToken);
            var direct = callbacks with { Browser = null, OfferFallbacks = false };
            try
            {
                return await SendClaimedAsync(sessionId, text, direct, null, lifetime.Token, false, null,
                    false, modelOverride, null, expectedSettings, null, browser: browser).ConfigureAwait(false);
            }
            catch (InvalidOperationException) when (browser.Closed)
            {
                // Closing the reader revokes the page before cancellation reaches the turn.
                // A concurrent authority check can observe that revocation first.
                browser.Dispose();
                throw new OperationCanceledException("Public reader disconnected.", browser.ClosedToken);
            }
        }
        if (callbacks?.LiveReply is { } share)
        {
            using var steering = callbacks.Steering;
            var live = TakeLiveReply(share);
            using (share)
            {
                Pause.EnsureRunning();
                RequireLiveTurn(live, sessionId, text, callbacks, attachments, unattended, accessOverride,
                    workspaceOnly, modelOverride, expectedWorkspace, queued);
                using var lease = Claim(sessionId);
                using var cancel = cancellationToken.Register(share.Dispose);
                CheckLiveReply(live);
                var direct = callbacks with { LiveReply = null, OfferFallbacks = false };
                return await SendClaimedAsync(sessionId, text, direct, null, cancellationToken, false, null,
                    false, modelOverride, null, expectedSettings, null, live: live).ConfigureAwait(false);
            }
        }
        if (Pause.IsPaused)
        {
            callbacks?.Steering?.Dispose();
            throw new DispatchPausedException();
        }
        return await SendAdmittedAsync(sessionId, text, callbacks, attachments, cancellationToken, unattended,
            accessOverride, workspaceOnly, modelOverride, expectedWorkspace, expectedSettings, queued).ConfigureAwait(false);
    }

    // A scheduler claim or server receipt already admitted this turn. A later pause only holds the next one.
    internal async Task<ChatMessage> SendAdmittedAsync(
        string sessionId, string text, TurnCallbacks? callbacks = null, IReadOnlyList<ChatAttachment>? attachments = null,
        CancellationToken cancellationToken = default, bool unattended = false, AccessMode? accessOverride = null,
        bool workspaceOnly = false, string? modelOverride = null, string? expectedWorkspace = null,
        Preferences? expectedSettings = null, QueueClaim? queued = null)
    {
        using var steering = callbacks?.Steering;
        using var lease = Claim(sessionId);
        return await SendClaimedAsync(sessionId, text, callbacks, attachments, cancellationToken, unattended,
            accessOverride, workspaceOnly, modelOverride, expectedWorkspace, expectedSettings, queued).ConfigureAwait(false);
    }

    // The caller holds the turn lease. A goal run keeps ownership through its evaluations and continuations.
    private async Task<ChatMessage> SendClaimedAsync(
        string sessionId, string text, TurnCallbacks? callbacks, IReadOnlyList<ChatAttachment>? attachments,
        CancellationToken cancellationToken, bool unattended, AccessMode? accessOverride, bool workspaceOnly,
        string? modelOverride, string? expectedWorkspace, Preferences? expectedSettings, QueueClaim? queued,
        ProviderOptions? expectedProvider = null, LiveGrant? live = null, BrowserConnection? browser = null)
    {
        if (callbacks?.Browser != null || browser == null && callbacks?.ReviewSnapshot != null ||
            browser != null && callbacks?.Reasoning != null)
            throw new InvalidOperationException("Connect the reader only to a direct, attended private turn.");
        if (callbacks?.LiveReply != null)
            throw new InvalidOperationException("Share only a direct, attended private text message.");
        var quote = callbacks?.Reply;
        if (quote != null)
        {
            if (live != null || browser != null || expectedProvider != null) throw ReplyChanged();
            ValidateReply(sessionId, text, callbacks!, attachments, unattended, accessOverride, workspaceOnly,
                modelOverride, expectedWorkspace, queued);
            CheckReply(quote);
            callbacks = callbacks! with { Reply = null, OfferFallbacks = false };
        }
        var recall = callbacks?.RecalledInput;
        if (recall != null)
        {
            if (unattended || workspaceOnly || modelOverride != null || expectedProvider != null || queued != null ||
                live != null || browser != null || attachments is { Count: > 0 } || accessOverride != null ||
                callbacks!.WorkspaceInput != null || callbacks.Fast != null || callbacks.Reasoning != null)
                throw new InvalidOperationException("Send recalled text alone in its private chat.");
            CheckRecall(sessionId, text, recall);
            callbacks = callbacks with { OfferFallbacks = false };
        }
        ReasoningTurn? reasoning = null;
        if (callbacks?.Reasoning != null)
        {
            reasoning = BeginReasoningTurn(sessionId, text, callbacks, attachments, unattended, accessOverride,
                workspaceOnly, modelOverride, expectedWorkspace, queued, expectedProvider, live);
            callbacks = callbacks with { Reasoning = null, OfferFallbacks = false };
        }
        FastTurn? fast = null;
        if (callbacks?.Fast != null)
        {
            fast = BeginFastTurn(sessionId, text, callbacks, attachments, unattended, accessOverride, workspaceOnly,
                modelOverride, expectedWorkspace, queued, expectedProvider, live);
            callbacks = callbacks with { Fast = null, OfferFallbacks = false };
        }
        bool messaging = unattended && accessOverride == AccessMode.Chat && callbacks?.MessagingStyle == true;
        string personality = workspaceOnly && !messaging ? "" : Personalities.Description(callbacks?.Personality);
        var session = Store.Get(sessionId) ?? throw new KeyNotFoundException("Chat not found.");
        if (session.ApiManaged && !workspaceOnly)
            throw new InvalidOperationException("This chat is shared with API clients. Branch it before adding a private message.");
        if (queued != null && (unattended || workspaceOnly || modelOverride != null || expectedSettings == null ||
            session.Workspace != queued.Workspace || session.Model != queued.Model ||
            !queued.Matches(Store.QueuedInputs(sessionId))))
            throw new InvalidOperationException("The selected conversation or queue changed. Review the remaining messages.");
        if (workspaceOnly && session.Workspace != expectedWorkspace)
            throw new InvalidOperationException("The selected conversation belongs to a different workspace.");
        if (session.Archived) throw new InvalidOperationException("Restore this archived chat before sending.");
        if (string.IsNullOrWhiteSpace(text) && attachments is not { Count: > 0 })
            throw new ArgumentException("Enter a message or attach a file.");
        if (attachments is { Count: > Attachments.Limit }) throw new ArgumentException("Too many attachments.");
        if (!workspaceOnly && !unattended) LiveReplyShare.RejectInvitation(text, attachments);
        var bundleInput = callbacks?.WorkspaceInput is { Bundle: not null } input ? input : null;
        if (bundleInput != null)
        {
            if (workspaceOnly || unattended || queued != null || expectedProvider != null || accessOverride != null ||
                callbacks!.MessagingStyle || callbacks.WorkerScope != null || attachments is { Count: > 0 })
                throw new InvalidOperationException("Send the skill bundle alone in an interactive private chat.");
            lock (_settingsLock) CheckBundle(bundleInput, session, bundleInput.Provider, text);
        }
        var stored = session;
        if (modelOverride != null) session = session with { Model = modelOverride };
        var provider = Provider(session.Model, out var settings, out var secrets, out var primary, session, quote);
        if (browser != null && !browser.SameRoute(primary)) throw ReaderChanged();
        if (reasoning != null) CheckReasoningTurn(reasoning, primary, beforeCommit: true);
        if (fast != null && primary != fast.Selection.Review.Provider) throw FastChanged();
        if (callbacks?.WorkspaceInput is { } reviewed)
        {
            if (workspaceOnly || unattended || queued != null || expectedProvider != null)
                throw new InvalidOperationException("Only a reviewed private message can use this file selection.");
            CheckWorkspaceInput(reviewed, stored, primary, text);
            reviewed.Claim(forSend: true);
        }
        if (expectedProvider != null && primary != expectedProvider)
            throw new InvalidOperationException("The selected provider changed. Review the goal before continuing.");
        if (expectedSettings != null && settings with { LastSession = expectedSettings.LastSession } != expectedSettings)
            throw new InvalidOperationException("The selected agent configuration changed. Review it before starting a new turn.");
        if (quote != null)
            settings = settings with { DisabledToolsets = settings.DisabledToolsets | Toolset.Delegation | Toolset.A2A | Toolset.History };
        if (!settings.Vision && attachments?.Any(a => a.MediaType.StartsWith("image/")) == true)
            throw new InvalidOperationException("Enable image input for a vision-capable model in Settings.");

        cancellationToken.ThrowIfCancellationRequested();
        callbacks ??= new();
        // Only the operator's main generation may switch. Summaries, reviewers and
        // subagents keep their own provider even after a fallback was accepted.
        var fallbacks = !unattended && !workspaceOnly && callbacks.WorkspaceInput == null && callbacks.OfferFallbacks && callbacks.Approve != null &&
            settings.Fallbacks != null ? InteractiveFallbacks(settings, provider, primary, callbacks) : null;
        var mode = accessOverride ?? settings.Access;
        if (unattended && mode == AccessMode.Ask) mode = AccessMode.ReadOnly;
        var state = ToolsFor(session, settings, mode);
        using var transient = mode == AccessMode.Chat ? state.Tools : null;
        var approve = mode == AccessMode.Ask && !unattended && !workspaceOnly ? callbacks.Approve : null;
        using var scope = state.Begin(callbacks, approve != null && !session.ApiManaged
            ? CreateWriteInbox(sessionId, "chat", secrets) : null);
        await using var mcp = await McpSession.ConnectAsync(Profile.Home,
            settings.Allows(Toolset.Mcp) ? approve : null, cancellationToken).ConfigureAwait(false);
        var reader = browser == null ? null : new ReaderTurn(browser.Reader, () => BrowserSecrets(browser), callbacks.ReviewSnapshot!);
        using var web = await WebTools.OpenAsync(Profile.Home,
            settings.Allows(Toolset.Web) ? approve : null, cancellationToken, secrets, reader).ConfigureAwait(false);
        if (browser != null)
            provider = _createProvider(primary with { AllowRequestRetries = false, BeforeRequestAsync = web.EnsureReaderAsync });
        using var a2a = A2aTools.Open(Profile.Home, session.Id, settings.Allows(Toolset.A2A) ? approve : null, secrets);
        foreach (var warning in mcp.Warnings.Concat(web.Warnings).Concat(a2a.Warnings)) callbacks.Warning?.Invoke(warning);
        var tools = new TurnTools(this, state.Tools, session, provider, settings, callbacks, mode, unattended, workspaceOnly, mcp, web, a2a, secrets, Usage);
        var snapshot = Store.ReadContext(sessionId, workspaceOnly, expectedWorkspace, cancellationToken);
        var history = snapshot.Active;
        var prompt = PrepareConversationPrompt(snapshot, session.Workspace, settings, mode, tools.Definitions,
            secrets, workspaceOnly, unattended, warning: callbacks.Warning);
        var pending = new List<ChatMessage>();
        if (history.FirstOrDefault()?.Role is not ("system" or "developer"))
        {
            if (history.Count == 0) pending.Add(new ChatMessage("system", prompt!.Stored));
            else
            {
                Store.EnsureSystemPrompt(sessionId, prompt!.Stored);
                history = Store.ActiveMessages(sessionId);
            }
        }
        string? initialTitle = session.Title == "New chat" && history.Count == 0
            ? TitleFrom(string.IsNullOrWhiteSpace(text) ? attachments![0].Name : text) : null;
        pending.Add(new ChatMessage("user", text, Attachments: attachments));
        cancellationToken.ThrowIfCancellationRequested();
        if (live != null) CheckLiveReply(live, primary);
        if (fast != null) CheckFastTurn(fast.Selection, fast.Boundary, beforeCommit: true);
        if (browser != null) await web.EnsureReaderAsync(cancellationToken).ConfigureAwait(false);
        if (reasoning != null) CheckReasoningTurn(reasoning, primary, beforeCommit: true);
        var committed = quote != null ? AppendReply(quote, primary, pending, prompt?.Enrollment, initialTitle) : bundleInput == null
            ? Store.AppendBatch(sessionId, pending, queued, prompt?.Enrollment, initialTitle,
                expectedLive: live?.Boundary ?? fast?.Boundary ?? browser?.Boundary ?? reasoning?.Boundary,
                expectedInput: recall?.Source)
            : AppendBundle(bundleInput, stored, primary, text, tools.Definitions, pending, prompt?.Enrollment,
                initialTitle, cancellationToken);
        if (browser != null) browser.Boundary = browser.Boundary! with { LastSequence = committed[^1].Sequence };
        if (quote != null) quote.ActiveSequence = committed[^1].Sequence;
        if (bundleInput != null)
            await Bundles.RecordUseAsync(bundleInput.Bundle!.Invocation, CancellationToken.None).ConfigureAwait(false);
        using var preview = live == null ? null : new LiveReplyPublication(live.Share, live.Masks, committed[^1].Sequence);
        callbacks.Committed?.Invoke(committed[^1]);
        ChatMessage[] replay = [.. history, .. committed];
        if (prompt != null) replay[0] = replay[0] with { Content = prompt.Effective };
        var transcript = ContextCompressor.Resume(replay);
        transcript = Personalities.Apply(transcript, personality);
        var compressor = new ContextCompressor(settings.ContextWindow, settings.OutputTokens,
            ContextCompressor.EstimateTools(tools.Definitions) + ContextCompressor.EstimateText(quote?.Prefix ?? ""),
            (prompt, ct) => provider.SummarizeAsync(prompt, Usage, ct)) { KnownSecrets = secrets };

        compressor.Compacted += result => Store.Compact(sessionId, result.ThroughSequence, result.Summary!, result.AfterSequence);

        Task Publish(ChatMessage message)
        {
            callbacks.Committed?.Invoke(message);
            return Task.CompletedTask;
        }

        void Usage(TokenUsage usage) => RecordUsage(usage, primary.Model);

        void RecordUsage(TokenUsage usage, string model)
        {
            if (usage.Tier != null) Store.AddTierUsage(sessionId, model, usage);
            else Store.AddUsage(sessionId, usage.InputTokens, usage.OutputTokens, model, usage.CachedTokens);
            callbacks.Usage?.Invoke(usage);
        }

        Task<ChatMessage> Commit(ChatMessage row)
        {
            var saved = Store.Append(sessionId, row);
            if (browser != null) browser.Boundary = browser.Boundary! with { LastSequence = saved.Sequence };
            if (quote != null) quote.ActiveSequence = saved.Sequence;
            preview?.Reset(saved.Sequence);
            return Task.FromResult(saved);
        }

        async Task<IReadOnlyList<ChatMessage>> SelectForReader(IReadOnlyList<ChatMessage> rows, CancellationToken token)
        {
            await web.EnsureReaderAsync(token).ConfigureAwait(false);
            var result = await compressor.SelectAsync(rows, token).ConfigureAwait(false);
            await web.EnsureReaderAsync(token).ConfigureAwait(false);
            return result;
        }

        var delta = callbacks.Delta ?? (_ => { });
        async Task<IReadOnlyList<ChatMessage>> SelectReplyAsync(IReadOnlyList<ChatMessage> rows, CancellationToken token)
        {
            CheckReply(quote!, primary, committed: true);
            var selected = await compressor.SelectAsync(rows, token).ConfigureAwait(false);
            CheckReply(quote!, primary, committed: true);
            return quote!.Project(selected, committed[^1]);
        }

        var generation = fast == null ? fallbacks ?? provider : _createProvider(primary with
        {
            FastWindow = fast.Window,
            AllowRequestRetries = false
        });
        async Task<IReadOnlyList<ChatMessage>> SelectReviewedAsync(IReadOnlyList<ChatMessage> rows, CancellationToken token)
        {
            CheckReasoningTurn(reasoning!, primary, beforeCommit: false);
            var selected = await compressor.SelectAsync(rows, token).ConfigureAwait(false);
            CheckReasoningTurn(reasoning!, primary, beforeCommit: false);
            return selected;
        }
        if (reasoning != null)
            generation = _createProvider(primary with
            {
                ReasoningEffort = reasoning.Selection.Effort, AllowRequestRetries = false,
                BeforeRequestAsync = token =>
                {
                    token.ThrowIfCancellationRequested();
                    CheckReasoningTurn(reasoning, primary, beforeCommit: false);
                    return Task.CompletedTask;
                }
            });
        var answer = await new AgentLoop(generation).RunAsync(transcript, tools.Definitions, tools.ExecuteAsync, Publish,
            preview?.Observe(delta) ?? delta, quote != null ? SelectReplyAsync :
                browser != null ? SelectForReader : reasoning != null ? SelectReviewedAsync : compressor.SelectAsync,
            usage => RecordUsage(usage, fallbacks?.ActiveModel ?? primary.Model),
            settings.MaxIterations, cancellationToken,
            Commit, callbacks.Steering)
            .ConfigureAwait(false);
        preview?.Dispose();
        if (browser == null && quote == null && settings.AutoReview && settings.Allows(Toolset.Memory | Toolset.Skills) && approve != null &&
            !cancellationToken.IsCancellationRequested)
        {
            try
            {
                var review = await _reviewer.ReviewAsync(sessionId, Store.Messages(sessionId), provider, approve,
                    onUsage: Usage, knownSecrets: secrets, cancellationToken: cancellationToken,
                    inputBudget: settings.ContextWindow - settings.OutputTokens).ConfigureAwait(false);
                if (review.Message.Length > 0) callbacks.Warning?.Invoke(review.Message);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                callbacks.Warning?.Invoke("The reply was saved, but its learning review could not finish.");
            }
        }
        return answer;
    }

    public async Task<LearningResult> LearnAsync(string sessionId, TurnCallbacks callbacks,
        string? focus = null, CancellationToken token = default)
    {
        Pause.EnsureRunning();
        using var lease = Claim(sessionId);
        var session = Store.Get(sessionId) ?? throw new KeyNotFoundException("Chat not found.");
        if (session.Archived) throw new InvalidOperationException("Restore this archived chat before reviewing it.");
        if (session.ApiManaged) throw new InvalidOperationException("Branch this shared API chat before reviewing it for private memories or skills.");
        if (Settings.Access != AccessMode.Ask || callbacks.Approve == null || !Settings.Allows(Toolset.Memory | Toolset.Skills))
            throw new InvalidOperationException("Learning requires Ask permissions, memory and skills, and an interactive operator.");
        var provider = Provider(session.Model, out var settings, out var secrets, out _, session);
        void Usage(TokenUsage usage)
        {
            Store.AddUsage(sessionId, usage.InputTokens, usage.OutputTokens,
                string.IsNullOrWhiteSpace(session.Model) ? settings.Model : session.Model, usage.CachedTokens);
            callbacks.Usage?.Invoke(usage);
        }
        return await _reviewer.ReviewAsync(sessionId, Store.Messages(sessionId), provider, callbacks.Approve,
            force: true, focus: focus, onUsage: Usage, knownSecrets: secrets, cancellationToken: token,
            inputBudget: settings.ContextWindow - settings.OutputTokens).ConfigureAwait(false);
    }

    public async Task<CompactionResult> CompressAsync(string sessionId, string? focus = null, CancellationToken token = default,
        string? modelOverride = null, Action<TokenUsage>? onUsage = null, bool previewOnly = false, int? keepLast = null)
    {
        token.ThrowIfCancellationRequested();
        if (!previewOnly) Pause.EnsureRunning();
        using var lease = Claim(sessionId);
        var session = Store.Get(sessionId) ?? throw new KeyNotFoundException("Chat not found.");
        if (session.Archived) throw new InvalidOperationException("Restore this archived chat before compressing.");
        if (session.ApiManaged && !previewOnly)
            throw new InvalidOperationException("Branch this shared API chat before changing its active context.");
        var model = modelOverride ?? session.Model;
        IChatProvider? provider = null;
        Preferences settings;
        string[] secrets;
        if (previewOnly)
        {
            lock (_settingsLock)
            {
                settings = _settings;
                secrets = KnownSecrets(_settings, _temporaryKey);
            }
        }
        else provider = Provider(model, out settings, out secrets, out _, session);
        void Usage(TokenUsage usage)
        {
            Store.AddUsage(sessionId, usage.InputTokens, usage.OutputTokens,
                string.IsNullOrWhiteSpace(model) ? settings.Model : model, usage.CachedTokens);
            onUsage?.Invoke(usage);
        }
        var compressor = new ContextCompressor(settings.ContextWindow, settings.OutputTokens,
            summarize: provider == null ? null : (prompt, ct) => provider.SummarizeAsync(prompt, Usage, ct)) { KnownSecrets = secrets };
        var snapshot = Store.ReadContext(sessionId, false, null, token);
        var active = snapshot.Active;
        if (snapshot.Prompt != null)
        {
            var tools = await DescribeForContextAsync(session.Workspace, settings, settings.Access, secrets,
                workspaceOnly: false, canUseDesktop: false, token).ConfigureAwait(false);
            var prompt = PrepareConversationPrompt(snapshot, session.Workspace, settings, settings.Access, tools, secrets,
                workspaceOnly: false, preview: true);
            active = [active[0] with { Content = prompt!.Effective }, .. active.Skip(1)];
        }
        var result = await compressor.CompressAsync(active, true, focus, token, keepLast).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        // Price live context inside the protected prefix, then return only the durable version to callers.
        if (snapshot.Prompt != null) result = result with { Messages = [snapshot.Active[0], .. result.Messages.Skip(1)] };
        if (!previewOnly && result.Changed && result.Summary != null)
            Store.Compact(sessionId, result.ThroughSequence, result.Summary, result.AfterSequence);
        return result;
    }

    private SessionTools ToolsFor(SessionInfo session, Preferences settings, AccessMode mode)
    {
        // HTTP and messaging sessions need no workspace receipts or in-memory to-do state.
        if (mode == AccessMode.Chat)
        {
            ForgetTools(session.Id);
            return new SessionTools(Profile.Home, null, mode, false);
        }
        if (!_sessions.TryGetValue(session.Id, out var state) ||
            state.Workspace != session.Workspace || state.Mode != mode || state.Vision != settings.Vision ||
            state.Docker != settings.Docker || state.Ssh != settings.Ssh)
        {
            ForgetTools(session.Id);
            state = new SessionTools(Profile.Home, session.Workspace, mode, settings.Vision, settings.Docker, settings.Ssh);
            _sessions[session.Id] = state;
        }
        // A different local client may have advanced the plan since the previous turn.
        state.Tools.RestorePlan(SavedPlan(session.Id));
        return state;
    }

    private void ForgetTools(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var state)) state.Tools.Dispose();
    }

    private async Task<string> RunRoutineAsync(Routine routine, RoutineExecution execution, CancellationToken cancellationToken)
    {
        if (routine.Draft.Delivery is { } target)
            return await RunReportAsync(routine, execution, target, cancellationToken).ConfigureAwait(false);
        var session = CreateChat(TitleFrom(routine.Name), routine.Workspace);
        try
        {
            execution.LinkSession(session.Id);
            var result = await SendAdmittedAsync(session.Id, routine.Prompt, cancellationToken: cancellationToken, unattended: true)
                .ConfigureAwait(false);
            return result.Content;
        }
        finally { ForgetTools(session.Id); }
    }

    public void Dispose()
    {
        CloseBrowsers();
        CloseLiveReplies();
        Retention.Stop();
        CloseMixtures();
        CloseSideJobs();
        CloseSideQuestions();
        CloseWorkers();
        CloseCodex();
        CloseLocalModels();
        foreach (var session in _sessions.Keys) ForgetTools(session);
        Library.Dispose();
        Images.Dispose();
        Portal.Dispose();
        _client.Dispose();
        DisposeStoreAfterMixtures();
    }

    // Workspace read receipts and the to-do list are scoped to this session. A transient
    // approval callback must never be retained after the originating turn completes.
    private sealed class SessionTools
    {
        private TurnCallbacks? _callbacks;
        public WorkspaceTools Tools { get; }
        public string? Workspace { get; }
        public AccessMode Mode { get; }
        public bool Vision { get; }
        public DockerTerminalOptions? Docker { get; }
        public SshTerminalOptions? Ssh { get; }

        public SessionTools(string home, string? workspace, AccessMode mode, bool vision, DockerTerminalOptions? docker = null,
            SshTerminalOptions? ssh = null)
        {
            Workspace = workspace;
            Mode = mode;
            Vision = vision;
            Docker = docker;
            Ssh = ssh;
            Tools = new WorkspaceTools(home, workspace, mode == AccessMode.Ask ? Approve : null, vision, docker: docker, ssh: ssh);
        }

        private Task<bool> Approve(ApprovalRequest request, CancellationToken token) =>
            _callbacks?.Approve?.Invoke(request, token) ?? Task.FromResult(false);

        public IDisposable Begin(TurnCallbacks callbacks, ILibraryInbox? inbox)
        {
            _callbacks = callbacks;
            Tools.Inbox = inbox;
            return new Scope(this);
        }

        private sealed class Scope(SessionTools state) : IDisposable
        {
            public void Dispose()
            {
                state.Tools.Inbox = null;
                state._callbacks = null;
            }
        }
    }
}
