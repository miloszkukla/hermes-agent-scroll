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
    public bool OfferFallbacks { get; init; }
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
    public SessionStore Store { get; }
    public BoardStore Board { get; }
    public RoutineScheduler Routines { get; }
    public WorkspaceTools Library { get; }
    public ImageGenerator Images { get; }
    public IReportChannels Reports { get; }
    public NousPortal Portal { get; }
    public Preferences Settings { get { lock (_settingsLock) return _settings; } }

    public AgentHost(Profile profile, Func<ProviderOptions, IChatProvider>? createProvider = null,
        IReportChannels? reports = null, NousPortal? portal = null)
    {
        Profile = profile;
        Reports = reports ?? new ReportChannels();
        Portal = portal ?? new NousPortal();
        _persisted = _settings = profile.Load();
        _createProvider = createProvider ?? (options => new HttpChatProvider(_client, options));
        Store = new SessionStore(profile.SessionsPath, profile.Name);
        _reviewer = new LearningReviewer(profile.Home, store: Store);
        Board = new BoardStore(profile.Home);
        Routines = new RoutineScheduler(profile.RoutinesPath, RunRoutineAsync) { CatchUpMissed = _settings.CatchUpMissed };
        Library = new WorkspaceTools(profile.Home, null);
        Images = new ImageGenerator(profile.Home);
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
            Profile.Remember(sessionId);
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

    public SessionInfo CreateChat(string? title = null, string? workspace = null, string? model = null) =>
        Store.Create(title ?? "New chat", workspace, model ?? Settings.Model);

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
        string title = Regex.Replace(text.Trim(), @"\s+", " ");
        if (title.Length == 0) return "New chat";
        return title.Length <= 80 ? title : title[..(char.IsHighSurrogate(title[78]) ? 78 : 79)] + "…";
    }

    public void ValidateModel(string? model)
    {
        lock (_settingsLock)
            ClientFor(_settings.Provider(_temporaryKey, model));
    }

    internal IChatProvider CreateSubagent(Preferences childSettings) =>
        _createProvider(childSettings.Provider());

    private IChatProvider Provider(string? requestedModel, out Preferences settings, out string[] secrets) =>
        Provider(requestedModel, out settings, out secrets, out _);

    private IChatProvider Provider(string? requestedModel, out Preferences settings, out string[] secrets, out ProviderOptions options)
    {
        lock (_settingsLock)
        {
            settings = _settings;
            var model = string.IsNullOrWhiteSpace(requestedModel) ? settings.Model : requestedModel;
            if (string.IsNullOrWhiteSpace(model))
                throw new InvalidOperationException("Choose a model in Settings before sending.");
            options = settings.Provider(_temporaryKey, model);
            secrets = KnownSecrets(settings, options.ApiKey);
            _apiPin?.CheckSecrets(secrets);
            var client = ClientFor(options);
            return client == _client ? _createProvider(options) : new HttpChatProvider(client, options);
        }
    }

    // FileShare.None provides a process lifetime lease. Never unlink the path while another
    // process could be opening it, or two owners could lock different inodes for the same chat.
    private FileStream Claim(string id)
    {
        var path = Path.Combine(Profile.Home, "leases");
        Directory.CreateDirectory(path);
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
        try { return new FileStream(Path.Combine(path, key), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
        catch (IOException ex) { throw new IOException("This chat is busy or its turn lease is unavailable.", ex); }
    }

    public void DeleteChat(string sessionId)
    {
        using var lease = Claim(sessionId);
        Store.Delete(sessionId);
        ForgetTools(sessionId);
    }

    public void ReleaseChat(string sessionId)
    {
        using var lease = Claim(sessionId);
        ForgetTools(sessionId);
    }

    public IReadOnlyList<WorkspaceCheckpoint> Checkpoints(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var state) ? state.Tools.Checkpoints : [];

    public ChatActivity Activity(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var state) ? state.Tools.Activity() : ChatActivity.Empty;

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
        using var steering = callbacks?.Steering;
        bool messaging = unattended && accessOverride == AccessMode.Chat && callbacks?.MessagingStyle == true;
        string personality = workspaceOnly && !messaging ? "" : Personalities.Description(callbacks?.Personality);
        using var lease = Claim(sessionId);
        var session = Store.Get(sessionId) ?? throw new KeyNotFoundException("Chat not found.");
        if (session.ApiManaged && !workspaceOnly)
            throw new InvalidOperationException("This chat is shared with API clients. Branch it before adding a private message.");
        if (queued != null && (unattended || workspaceOnly || modelOverride != null || expectedSettings == null ||
            session.Workspace != queued.Workspace || session.Model != queued.Model ||
            Store.QueuedInputs(sessionId).FirstOrDefault()?.Id != queued.InputId))
            throw new InvalidOperationException("The selected conversation or queue changed. Review the remaining messages.");
        if (workspaceOnly && session.Workspace != expectedWorkspace)
            throw new InvalidOperationException("The selected conversation belongs to a different workspace.");
        if (session.Archived) throw new InvalidOperationException("Restore this archived chat before sending.");
        if (string.IsNullOrWhiteSpace(text) && attachments is not { Count: > 0 })
            throw new ArgumentException("Enter a message or attach a file.");
        if (attachments is { Count: > Attachments.Limit }) throw new ArgumentException("Too many attachments.");
        if (modelOverride != null) session = session with { Model = modelOverride };
        var provider = Provider(session.Model, out var settings, out var secrets, out var primary);
        if (expectedSettings != null && settings with { LastSession = expectedSettings.LastSession } != expectedSettings)
            throw new InvalidOperationException("The selected agent configuration changed. Review it before starting a new turn.");
        if (!settings.Vision && attachments?.Any(a => a.MediaType.StartsWith("image/")) == true)
            throw new InvalidOperationException("Enable image input for a vision-capable model in Settings.");

        cancellationToken.ThrowIfCancellationRequested();
        callbacks ??= new();
        // Only the operator's main generation may switch. Summaries, reviewers and
        // subagents keep their own provider even after a fallback was accepted.
        var fallbacks = !unattended && !workspaceOnly && callbacks.OfferFallbacks && callbacks.Approve != null &&
            settings.Fallbacks != null ? InteractiveFallbacks(settings, provider, primary, callbacks) : null;
        var mode = accessOverride ?? settings.Access;
        if (unattended && mode == AccessMode.Ask) mode = AccessMode.ReadOnly;
        var state = ToolsFor(session, settings, mode);
        using var transient = mode == AccessMode.Chat ? state.Tools : null;
        using var scope = state.Begin(callbacks);
        var approve = mode == AccessMode.Ask && !unattended && !workspaceOnly ? callbacks.Approve : null;
        await using var mcp = await McpSession.ConnectAsync(Profile.Home,
            settings.Allows(Toolset.Mcp) ? approve : null, cancellationToken).ConfigureAwait(false);
        using var web = await WebTools.OpenAsync(Profile.Home,
            settings.Allows(Toolset.Web) ? approve : null, cancellationToken, secrets).ConfigureAwait(false);
        using var a2a = A2aTools.Open(Profile.Home, session.Id, settings.Allows(Toolset.A2A) ? approve : null, secrets);
        foreach (var warning in mcp.Warnings.Concat(web.Warnings).Concat(a2a.Warnings)) callbacks.Warning?.Invoke(warning);
        var tools = new TurnTools(this, state.Tools, session, provider, settings, callbacks, mode, unattended, workspaceOnly, mcp, web, a2a, secrets, Usage);
        var history = Store.ActiveMessages(sessionId);
        var pending = new List<ChatMessage>();
        if (history.FirstOrDefault()?.Role != "system")
        {
            var prompt = SystemPromptBuilder.Build(mode == AccessMode.Chat ? null : session.Workspace,
                systemPrompt: workspaceOnly || string.IsNullOrWhiteSpace(settings.Instructions) ? null : settings.Instructions,
                skills: workspaceOnly || mode == AccessMode.Chat ? null :
                    state.Tools.BuildSystemPrompt(settings.Allows(Toolset.Memory), settings.Allows(Toolset.Skills)),
                home: workspaceOnly ? null : Profile.Home, contextWindow: settings.ContextWindow,
                includeProjectFiles: !workspaceOnly && settings.ReadProjectFiles && mode != AccessMode.Chat && session.Workspace != null);
            if (history.Count == 0) pending.Add(new ChatMessage("system", prompt));
            else
            {
                Store.EnsureSystemPrompt(sessionId, prompt);
                history = Store.ActiveMessages(sessionId);
            }
        }
        if (session.Title == "New chat" && history.Count == 0)
            Store.Rename(sessionId, TitleFrom(string.IsNullOrWhiteSpace(text) ? attachments![0].Name : text));
        pending.Add(new ChatMessage("user", text, Attachments: attachments));
        cancellationToken.ThrowIfCancellationRequested();
        var committed = Store.AppendBatch(sessionId, pending, queued);
        callbacks.Committed?.Invoke(committed[^1]);
        var transcript = ContextCompressor.Resume([.. history, .. committed]);
        transcript = Personalities.Apply(transcript, personality);
        var compressor = new ContextCompressor(settings.ContextWindow, settings.OutputTokens,
            ContextCompressor.EstimateTools(tools.Definitions),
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
            Store.AddUsage(sessionId, usage.InputTokens, usage.OutputTokens, model, usage.CachedTokens);
            callbacks.Usage?.Invoke(usage);
        }

        var answer = await new AgentLoop(fallbacks ?? provider).RunAsync(transcript, tools.Definitions, tools.ExecuteAsync, Publish,
            callbacks.Delta ?? (_ => { }), compressor.SelectAsync, usage => RecordUsage(usage, fallbacks?.ActiveModel ?? primary.Model),
            settings.MaxIterations, cancellationToken,
            row => Task.FromResult(Store.Append(sessionId, row)), steering)
            .ConfigureAwait(false);
        if (settings.AutoReview && settings.Allows(Toolset.Memory | Toolset.Skills) && approve != null &&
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
        using var lease = Claim(sessionId);
        var session = Store.Get(sessionId) ?? throw new KeyNotFoundException("Chat not found.");
        if (session.Archived) throw new InvalidOperationException("Restore this archived chat before reviewing it.");
        if (session.ApiManaged) throw new InvalidOperationException("Branch this shared API chat before reviewing it for private memories or skills.");
        if (Settings.Access != AccessMode.Ask || callbacks.Approve == null || !Settings.Allows(Toolset.Memory | Toolset.Skills))
            throw new InvalidOperationException("Learning requires Ask permissions, memory and skills, and an interactive operator.");
        var provider = Provider(session.Model, out var settings, out var secrets);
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
        else provider = Provider(model, out settings, out secrets);
        void Usage(TokenUsage usage)
        {
            Store.AddUsage(sessionId, usage.InputTokens, usage.OutputTokens,
                string.IsNullOrWhiteSpace(model) ? settings.Model : model, usage.CachedTokens);
            onUsage?.Invoke(usage);
        }
        var compressor = new ContextCompressor(settings.ContextWindow, settings.OutputTokens,
            summarize: provider == null ? null : (prompt, ct) => provider.SummarizeAsync(prompt, Usage, ct)) { KnownSecrets = secrets };
        var result = await compressor.CompressAsync(Store.ActiveMessages(sessionId), true, focus, token, keepLast).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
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
            var result = await SendAsync(session.Id, routine.Prompt, cancellationToken: cancellationToken, unattended: true)
                .ConfigureAwait(false);
            return result.Content;
        }
        finally { ForgetTools(session.Id); }
    }

    public void Dispose()
    {
        foreach (var session in _sessions.Keys) ForgetTools(session);
        Library.Dispose();
        Images.Dispose();
        Portal.Dispose();
        _client.Dispose();
        Store.Dispose();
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

        public IDisposable Begin(TurnCallbacks callbacks)
        {
            _callbacks = callbacks;
            return new Scope(this);
        }

        private sealed class Scope(SessionTools state) : IDisposable
        {
            public void Dispose() => state._callbacks = null;
        }
    }
}
