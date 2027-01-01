using Hermes.Context;
using Hermes.Core;
using Hermes.LocalModels;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application;

/// <summary>A text conversation with one explicitly launched server. Its credential and transport never enter a profile.</summary>
public sealed class LocalModelSession : IAsyncDisposable
{
    internal const string Prompt = "You are Hermes, a helpful assistant in a private local text chat. No tools are available.";
    private readonly AgentHost _owner;
    private readonly LocalServer _server;
    private readonly HttpClient _client;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private Task? _shutdown;

    internal SessionRoute Route { get; }
    internal IChatProvider Provider { get; }
    public string SessionId { get; }
    public string Model { get; }
    public int ContextLength { get; }
    public int OutputTokens { get; }
    public Task Completion => _server.Completion;
    public bool IsRunning => !_stop.IsCancellationRequested && _server.IsRunning;

    internal LocalModelSession(AgentHost owner, LocalServer server, LocalModelInfo info)
    {
        _owner = owner;
        _server = server;
        _client = server.CreateClient();
        Model = info.Model;
        ContextLength = info.ContextLength;
        OutputTokens = info.OutputTokens;
        // A fresh launch never inherits approval for an earlier local model, even on a reused port.
        Route = new SessionRoute(Guid.NewGuid().ToString("N"), "Local GGUF · " + Model);
        try
        {
            var options = new ProviderOptions(ProviderKind.ChatCompletions, server.BaseUrl, Model, server.GetApiKey(), OutputTokens)
                { AllowRequestRetries = false };
            Provider = new LocalTextProvider(new HttpChatProvider(_client, options), server.GetApiKey());
            SessionId = owner.Store.CreateBound(null, null, Model, Route, localModel: true).Id;
        }
        catch
        {
            _client.Dispose();
            throw;
        }
    }

    public async Task<ChatMessage> SendAsync(string text, TurnCallbacks? callbacks = null, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (!await _turn.WaitAsync(0, token).ConfigureAwait(false))
            throw new InvalidOperationException("The local model is already answering.");
        try
        {
            if (!IsRunning) throw new InvalidOperationException("The local model stopped. Review a new launch to continue.");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
            return await _owner.SendLocalModelAsync(this, text, callbacks ?? new(), linked.Token).ConfigureAwait(false);
        }
        finally { _turn.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_shutdown ??= StopAsync());
    }

    private async Task StopAsync()
    {
        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            _client.Dispose();
            await _server.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await _turn.WaitAsync().ConfigureAwait(false);
            _turn.Release();
            _owner.ReleaseLocalSession(this);
            _stop.Dispose();
        }
    }

    internal sealed class LocalTextProvider(IChatProvider provider, string key) : IChatProvider
    {
        public async Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools, Action<string> onText, Action<TokenUsage>? onUsage = null,
            CancellationToken cancellationToken = default)
        {
            // Hold only a potential prefix of the key. Even partial replies are saved when a stream fails.
            string pending = "";
            void Append(string chunk)
            {
                string text = pending.Length == 0 ? chunk : pending + chunk;
                if (text.Contains(key, StringComparison.Ordinal)) throw UnsafeReply();
                int keep = Math.Min(text.Length, key.Length - 1);
                while (keep > 0 && !text.AsSpan(^keep..).SequenceEqual(key.AsSpan(0, keep))) keep--;
                pending = text[^keep..];
                if (text.Length > keep) onText(text[..^keep]);
            }

            ChatMessage reply;
            try
            {
                reply = await provider.CompleteAsync(messages, [], Append, onUsage, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex.ToString().Contains(key, StringComparison.Ordinal))
            {
                throw UnsafeReply();
            }
            if (reply.Content.Contains(key, StringComparison.Ordinal)) throw UnsafeReply();
            if (reply.ToolCalls?.Count > 0) throw new InvalidDataException("This local chat accepts text replies only.");
            if (pending.Length > 0) onText(pending);
            return new("assistant", reply.Content, IsError: reply.IsError);
        }

        private static InvalidDataException UnsafeReply() =>
            new("The local server exposed its private credential. The response was rejected.");
    }
}

public sealed partial class AgentHost
{
    private readonly CancellationTokenSource _localLifetime = new();
    private LocalModelSession? _localChat;
    private bool _launchingLocal;

    public async Task<LocalModelSession?> StartLocalModelAsync(string modelPath, string executable, ApprovalHandler approval,
        int? contextLength = null, int? outputTokens = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(approval);
        Pause.EnsureRunning();
        if (!LocalServerSupport.IsSupported) throw new PlatformNotSupportedException(LocalServerSupport.Detail);
        lock (_settingsLock)
        {
            if (_launchingLocal || _localChat != null)
                throw new InvalidOperationException("Stop the existing local model before launching another one.");
            ObjectDisposedException.ThrowIf(_localLifetime.IsCancellationRequested, this);
            _launchingLocal = true;
        }

        LocalServer? server = null;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _localLifetime.Token);
            var ct = linked.Token;
            using var held = await Task.Run(() => ModelIntegrity.Open(Profile, modelPath, requireStaged: false, ct), ct).ConfigureAwait(false);
            var model = held.File;
            using var engine = await Task.Run(() => LocalFiles.OpenExecutable(executable, ct), ct).ConfigureAwait(false);
            var info = await Task.Run(() => LocalModelInspector.Inspect(model, contextLength, outputTokens, LocalCapacity.Detect(), ct), ct)
                .ConfigureAwait(false);
            LocalModelInspector.ValidateLaunch(info);
            await Task.Run(() => held.VerifyContent(ct), ct).ConfigureAwait(false);
            var request = LocalModelInspector.Review(engine, info);
            if (held.Digest != null)
                request = request with { Details = request.Details + "\n\nVerified model SHA-256   " + held.Digest };
            held.Recheck(ct);
            Pause.EnsureRunning();
            if (!await approval(request, ct).ConfigureAwait(false)) return null;
            ct.ThrowIfCancellationRequested();
            Pause.EnsureRunning();
            if (held.Digest != null)
            {
                await Task.Run(() => held.VerifyContent(ct), ct).ConfigureAwait(false);
                Pause.EnsureRunning();
            }

            void Verify(CancellationToken cancellation)
            {
                engine.Recheck(cancellation);
                held.Recheck(cancellation);
            }
            var live = LocalCapacity.Detect();
            var fit = LocalCapacity.Estimate(info.Header, live, info.ContextLength);
            if (info.Fit.State != LocalFitState.Unknown && fit.State == LocalFitState.Unknown)
                throw new InvalidOperationException("The available memory could no longer be verified. Review the model again.");
            info = info with { Hardware = live, Fit = fit };
            LocalModelInspector.ValidateLaunch(info);
            var launch = new LocalServerOptions(engine, model, info.Model, info.ContextLength);
            server = await LocalServer.StartAsync(launch, Verify, ct).ConfigureAwait(false);
            Verify(ct);
            lock (_settingsLock)
            {
                ct.ThrowIfCancellationRequested();
                if (!server.IsRunning) throw new InvalidOperationException("The local model stopped before the chat opened.");
                _localChat = new LocalModelSession(this, server, info);
                server = null;
                return _localChat;
            }
        }
        finally
        {
            try { if (server != null) await server.DisposeAsync().ConfigureAwait(false); }
            finally { lock (_settingsLock) _launchingLocal = false; }
        }
    }

    internal void ReleaseLocalSession(LocalModelSession session)
    {
        lock (_settingsLock)
            if (_localChat == session) _localChat = null;
    }

    private void CloseLocalModels()
    {
        _localLifetime.Cancel();
        LocalModelSession? session;
        lock (_settingsLock) session = _localChat;
        session?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    internal async Task<ChatMessage> SendLocalModelAsync(LocalModelSession local, string text,
        TurnCallbacks callbacks, CancellationToken token)
    {
        Pause.EnsureRunning();
        using var lease = Claim(local.SessionId);
        var id = local.SessionId;
        var (chat, route) = Store.Destination(id);
        if (!local.IsRunning || route != local.Route || chat.Archived || chat.ApiManaged ||
            chat.Model != local.Model || chat.Workspace != null || Store.QueuedInputs(id).Count > 0)
            throw new InvalidOperationException("The local conversation changed. Inspect the saved chat before continuing.");
        if (callbacks.WorkspaceInput != null || callbacks.Steering != null)
            throw new InvalidOperationException("Send plain text in a local model chat.");
        if (ContextCompressor.EstimateText(text) > local.ContextLength - local.OutputTokens - 64)
            throw new ArgumentException("The message exceeds this model’s context. Send a shorter message.");

        var saved = Store.ActiveMessages(id);
        List<ChatMessage> input = [];
        if (saved.Count == 0) input.Add(new("system", LocalModelSession.Prompt));
        input.Add(new("user", text));
        token.ThrowIfCancellationRequested();
        var committed = Store.AppendBatch(id, input, null, null, saved.Count == 0 ? TitleFrom(text) : null);
        callbacks.Committed?.Invoke(committed[^1]);
        var transcript = ContextCompressor.Resume([.. saved, .. committed]);
        var compressor = new ContextCompressor(local.ContextLength, local.OutputTokens);
        compressor.Compacted += result => Store.Compact(id, result.ThroughSequence, result.Summary!, result.AfterSequence);

        void Usage(TokenUsage usage)
        {
            Store.AddUsage(id, usage.InputTokens, usage.OutputTokens, local.Model, usage.CachedTokens);
            callbacks.Usage?.Invoke(usage);
        }

        return await new AgentLoop(local.Provider).RunAsync(transcript, [],
            (_, _) => throw new InvalidOperationException("Local model tools are disabled."),
            row => { callbacks.Committed?.Invoke(row); return Task.CompletedTask; },
            callbacks.Delta ?? (_ => { }), compressor.SelectAsync, Usage, 1, token,
            row => Task.FromResult(Store.Append(id, row))).ConfigureAwait(false);
    }
}
