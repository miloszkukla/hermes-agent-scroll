using System.Diagnostics;
using System.Threading.Channels;
using Hermes.Speech;

namespace Hermes.Messaging;

/// <summary>Usage for the current conversation only. No account or provider details.</summary>
public sealed record MessagingUsage(long InputTokens, long OutputTokens, long CachedTokens = 0, long? Requests = null);

/// <summary>Starts only explicitly configured bots. All event and delivery content stays out of logs.</summary>
public static class MessagingHost
{
    public const string PausedReply = "Hermes is paused. Please send your request again after service resumes.";

    // The callback reads only the operator's pause flag. A failed check cannot authorize
    // a provider call or carry private diagnostic details to a remote sender.
    public static bool DispatchPaused(Func<bool>? isPaused)
    {
        try { return isPaused?.Invoke() == true; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return true; }
    }

    public static bool TelegramVoiceEnabled => AdapterSettings.VoiceEnabled(Environment.GetEnvironmentVariable);

    public static IReadOnlyList<string> ConfiguredPlatforms(SpeechOptions? transcription = null) =>
        AdapterSettings.Load(Environment.GetEnvironmentVariable, transcription).Select(s => s.Platform).ToArray();

    public static async Task RunAsync(
        string databasePath,
        Func<IncomingMessage, CancellationToken, Task<string>> createConversation,
        Func<string, IncomingMessage, CancellationToken, Task<string>> respond,
        CancellationToken cancellationToken = default,
        Action<string>? log = null,
        SpeechOptions? transcription = null,
        Func<string, IncomingMessage, CancellationToken, Task<MessagingUsage>>? usage = null,
        MessagingControlHandler? control = null,
        Func<bool>? isPaused = null,
        MessagingTransferHandler? transfer = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settings = AdapterSettings.Load(Environment.GetEnvironmentVariable, transcription);
        if (settings.Count == 0)
            throw new InvalidOperationException("Configure a bot or local bridge and its allowed user IDs. See docs/Messaging.md.");
        using var ledger = new MessageLedger(databasePath);
        if (ledger.Interrupted > 0)
            log?.Invoke($"Skipped {ledger.Interrupted} interrupted turns or deliveries with uncertain outcomes.");
        using var client = CreateClient(local: false);
        using var localClient = CreateClient(local: true);
        using var speech = settings.Any(s => s.VoiceRoute != null) ? new SpeechClient() : null;
        await RunConfiguredAsync(settings, ledger, client, createConversation, respond, cancellationToken, log, localClient, speech, usage,
            control: control, isPaused: isPaused, transfer: transfer)
            .ConfigureAwait(false);
    }

    internal static HttpClient CreateClient(bool local)
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = !local,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        })
        {
            Timeout = TimeSpan.FromSeconds(55),
            MaxResponseContentBufferSize = 8 * 1024 * 1024
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("HermesDesktop/1.0");
        return client;
    }

    internal static async Task RunConfiguredAsync(
        IReadOnlyList<AdapterSettings> settings, MessageLedger ledger, HttpClient client,
        Func<IncomingMessage, CancellationToken, Task<string>> createConversation,
        Func<string, IncomingMessage, CancellationToken, Task<string>> respond,
        CancellationToken cancellationToken,
        Action<string>? log = null,
        HttpClient? localClient = null,
        SpeechClient? speech = null,
        Func<string, IncomingMessage, CancellationToken, Task<MessagingUsage>>? usage = null,
        IEmailTransport? emailTransport = null,
        MessagingControlHandler? control = null,
        Func<bool>? isPaused = null,
        MessagingTransferHandler? transfer = null)
    {
        using var platforms = PlatformRun.Start(ledger.DatabasePath, settings.Select(s => s.Platform).ToArray(), cancellationToken);
        await TogetherAsync(settings.Select<AdapterSettings, Func<CancellationToken, Task>>(item => async token =>
        {
            PlatformAdapter adapter = item.Platform switch
            {
                "telegram" => new TelegramAdapter(item, client, speech),
                "discord" => new DiscordAdapter(item, client),
                "slack" => new SlackAdapter(item, client),
                "matrix" => new MatrixAdapter(item, client, ledger, log),
                "mattermost" => new MattermostAdapter(item, client),
                "signal" => new SignalAdapter(item, localClient ?? client),
                "whatsapp" => new WhatsAppAdapter(item, localClient ?? client),
                "email" => new EmailAdapter(item, client, ledger, emailTransport ?? new MailKitTransport(item)),
                _ => throw new NotSupportedException()
            };
            if (!await RetryAsync(platforms, adapter, adapter.IdentifyAsync, token, log).ConfigureAwait(false)) return;
            adapter.ListenerReady = () => platforms.Connected(item.Platform);
            var pump = new MessagePump(ledger, adapter, createConversation, respond, log, usage, control, isPaused, transfer);
            log?.Invoke(item.IsBridge ? $"{item.Platform} bridge connected." : $"{item.Platform} bot authenticated.");
            if (item.VoiceRoute != null)
                log?.Invoke("Telegram voice notes enabled. Allowed audio goes to the profile's transcription service.");
            await TogetherAsync([
                pump.RunAsync,
                async ct =>
                {
                    if (!await RetryAsync(platforms, adapter, inner => adapter.ListenAsync(pump.Offer, inner),
                        ct, log, listen: true).ConfigureAwait(false)) pump.Complete();
                }
            ], token).ConfigureAwait(false);
        }), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException($"Check the {string.Join(", ", settings.Select(s => s.Platform))} bot credentials, permissions and listener settings.");
    }

    private static async Task<bool> RetryAsync(PlatformRun platforms, PlatformAdapter adapter,
        Func<CancellationToken, Task> action, CancellationToken token, Action<string>? log, bool listen = false)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            long started = Environment.TickCount64;
            try
            {
                await action(token).ConfigureAwait(false);
                if (!listen)
                    return true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
            catch (ConfigurationFailure)
            {
                platforms.Failed(adapter.Settings.Platform);
                if (platforms.Count > 1)
                    log?.Invoke($"{adapter.Settings.Platform} stopped. Check credentials, permissions and listener settings.");
                return false;
            }
            catch (Exception ex) when (PlatformAdapter.IsTransportError(ex))
            {
                // Transport exceptions can include a bot token or signed socket URL.
            }
            token.ThrowIfCancellationRequested();
            int seconds = platforms.Retry(adapter.Settings.Platform, Environment.TickCount64 - started > 60_000);
            log?.Invoke($"{adapter.Settings.Platform} disconnected. Retrying in {seconds} seconds.");
            await platforms.AdmitRetryAsync(adapter.Settings.Platform, token).ConfigureAwait(false);
        }
    }

    internal static async Task TogetherAsync(IEnumerable<Func<CancellationToken, Task>> actions, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        // An adapter with a permanent configuration failure closes just its
        // own listener. Its workers drain admitted rows and peers keep running.
        async Task Run(Func<CancellationToken, Task> action)
        {
            try { await action(stop.Token).ConfigureAwait(false); }
            catch
            {
                if (!stop.IsCancellationRequested) await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }
        await Task.WhenAll(actions.Select(Run)).ConfigureAwait(false);
    }
}

internal sealed partial class MessagePump(
    MessageLedger ledger,
    PlatformAdapter adapter,
    Func<IncomingMessage, CancellationToken, Task<string>> createConversation,
    Func<string, IncomingMessage, CancellationToken, Task<string>> respond,
    Action<string>? log = null,
    Func<string, IncomingMessage, CancellationToken, Task<MessagingUsage>>? usage = null,
    MessagingControlHandler? control = null,
    Func<bool>? isPaused = null,
    MessagingTransferHandler? transfer = null)
{
    private const int ParallelRoutes = 4;
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(ParallelRoutes);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Turn> _active = new(StringComparer.Ordinal);
    private bool Paused => MessagingHost.DispatchPaused(isPaused);

    private string? PauseReply(IncomingMessage message, string? command, MessagingControl? request, string option)
    {
        if (command is ChatControl.Help or ChatControl.Status or ChatControl.Usage or ChatControl.Invalid or ChatControl.Stop ||
            command is ChatControl.Start or ChatControl.WhoAmI ||
            command == TransferControl.Command && TransferControl.Local(message.Text) ||
            command is ChatControl.Mute or ChatControl.Footer && option is "status" or "?" ||
            request?.CanRunWhenPaused == true || !Paused)
            return null;
        if (request?.Command == MessagingCommand.Resume)
        {
            var current = ledger.GetRoute(message.ScopeId);
            return ledger.Resume(message.ScopeId, current, request.Argument).Reply ?? MessagingHost.PausedReply;
        }
        return MessagingHost.PausedReply;
    }

    private sealed class Turn(CancellationToken host)
    {
        internal CancellationTokenSource Source { get; } = CancellationTokenSource.CreateLinkedTokenSource(host);
        internal Task? Cancellation { get; private set; }
        internal bool Generating { get; set; }
        internal void Stop() => Cancellation ??= Source.CancelAsync();
    }

    internal void Offer(IncomingMessage message)
    {
        if (!adapter.Settings.Permits(message, adapter.BotId))
            return;
        lock (_gate)
        {
            var command = ChatControl.Read(message, out var request, out var option);
            _active.TryGetValue(message.ScopeId, out var current);
            string? reply = PauseReply(message, command, request, option);
            bool reset = reply == null && command == ChatControl.Reset && (request == null || control != null) &&
                current?.Generating == true;
            // A replayed stop or reset must never cancel a replacement turn.
            if (!ledger.Enqueue(message, reset, reply))
                return;
            if (command == ChatControl.Stop || reset) current?.Stop();
            if (reset) _active.Remove(message.ScopeId);
        }
        _wake.Writer.TryWrite(true);
    }

    internal Task RunAsync(CancellationToken token) =>
        MessagingHost.TogetherAsync(Enumerable.Repeat<Func<CancellationToken, Task>>(WorkerAsync, ParallelRoutes), token);

    internal void Complete() => _wake.Writer.TryComplete();

    private async Task WorkerAsync(CancellationToken token)
    {
        while (true)
        {
            await DrainAsync(token).ConfigureAwait(false);
            try { await _wake.Reader.ReadAsync(token).ConfigureAwait(false); }
            catch (ChannelClosedException) { return; }
        }
    }

    internal async Task DrainAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            MessageLedger.Work item;
            string lane;
            Turn turn;
            lock (_gate)
            {
                if (ledger.Take(adapter.Settings.Platform, adapter.BotId, _active.Keys) is not { } next)
                    return;
                item = next;
                lane = ChatControl.Lane(item.Message);
                turn = new Turn(token);
                // A reset may arrive while the provider is still starting synchronously.
                turn.Generating = item.Reply == null && (ChatControl.Read(item.Message, out var request) is null or TransferControl.Command ||
                    request?.Command is MessagingCommand.Retry or MessagingCommand.Compress);
                _active.Add(lane, turn);
            }
            try
            {
                await ProcessAsync(item, turn).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (turn.Source.IsCancellationRequested && !token.IsCancellationRequested)
            {
                // The admitting stop or reset already made this row terminal.
            }
            finally
            {
                // A reset may already have handed this lane to a new conversation.
                lock (_gate)
                    if (_active.GetValueOrDefault(lane) == turn) _active.Remove(lane);
                if (turn.Cancellation != null)
                    await turn.Cancellation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                turn.Source.Dispose();
            }
        }
    }

    private async Task ProcessAsync(MessageLedger.Work item, Turn turn)
    {
        var token = turn.Source.Token;
        token.ThrowIfCancellationRequested();
        var message = item.Message;
        // A queued event or reply may outlive its sender's permission.
        if (!adapter.Settings.Permits(message, adapter.BotId))
        {
            ledger.Finish(item.Id, "denied");
            return;
        }

        if (item.TransferRevision != null || TransferControl.Reserved(message.Text))
        {
            await ProcessTransferAsync(item, token).ConfigureAwait(false);
            return;
        }

        if (item.Reply != null)
        {
            try
            {
                await adapter.SendAsync(message, item.Reply, token).ConfigureAwait(false);
                ledger.Finish(item.Id, "sent");
            }
            catch (Exception)
            {
                token.ThrowIfCancellationRequested();
                ledger.Finish(item.Id, "unknown");
                log?.Invoke($"{message.Platform} delivery failed or is unconfirmed. Skipping automatic resend.");
            }
            return;
        }

        MessagingControlResult answer;
        string? title = null;
        try
        {
            message = message with { Personality = ledger.GetPersonality(message.ScopeId), Model = ledger.GetModel(message.ScopeId) };
            string? command = ChatControl.Read(message, out var request, out var option);
            if (command == ChatControl.Start)
            {
                // A queued platform ping from an older journal must not become a prompt.
                ledger.Finish(item.Id, "start");
                return;
            }
            if (PauseReply(message, command, request, option) is { } paused)
                answer = new(paused);
            else if (request != null)
            {
                answer = await ControlAsync(message, request, token).ConfigureAwait(false);
                if (answer.SessionId != null && request.Command is MessagingCommand.Title or MessagingCommand.New or MessagingCommand.Branch)
                    title = request.Argument.Length != 0 ? request.Argument : "Branch " + answer.SessionId[..Math.Min(8, answer.SessionId.Length)];
            }
            else if (command == ChatControl.Reset)
            {
                string session = await createConversation(message with { Model = null }, token).ConfigureAwait(false);
                ArgumentException.ThrowIfNullOrWhiteSpace(session);
                answer = new("Started a new chat.", SessionId: session, Model: MessagingModelSelection.Reset);
            }
            else
                answer = new(await AnswerAsync(message, command, token).ConfigureAwait(false));
            if (string.IsNullOrWhiteSpace(answer.Reply))
                answer = new("The model returned an empty reply.");
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            if (Paused) answer = new(MessagingHost.PausedReply);
            else
            {
                log?.Invoke($"{message.Platform} turn failed. Check the selected model and profile.");
                answer = new("I couldn't complete this turn. Try again or use /new to start a fresh chat.");
            }
        }
        token.ThrowIfCancellationRequested();
        if (!adapter.Settings.Permits(item.Message, adapter.BotId))
        {
            ledger.Finish(item.Id, "denied");
            return;
        }
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            ledger.Ready(item.Id, answer.Reply, answer.SessionId, answer.Personality, answer.Model, title);
            turn.Generating = false;
        }
    }

    private async Task<MessagingControlResult> ControlAsync(IncomingMessage message, MessagingControl request, CancellationToken token)
    {
        string? current = ledger.GetRoute(message.ScopeId);
        if (request.Command == MessagingCommand.Title && request.Argument.Length == 0)
            return new(ledger.Title(message.ScopeId, current));
        if (request.Command == MessagingCommand.Resume)
        {
            var (target, reply) = ledger.Resume(message.ScopeId, current, request.Argument);
            if (reply != null) return new(reply);
            request = request with { Argument = target! };
        }
        if (control == null) return new("This command is unavailable for this chat.");
        long started = Stopwatch.GetTimestamp();
        var result = await control(current, message, request, token).ConfigureAwait(false);
        if (request.Command == MessagingCommand.Retry && result.SessionId != null)
            return result with { Reply = ChatControl.WithFooter(message, result.Reply, started) };
        if (request.Command == MessagingCommand.Resume && result.SessionId != null && result.SessionId != request.Argument)
            return new("Unable to confirm that conversation. The current chat is unchanged.");
        return result;
    }

    private async Task<string> AnswerAsync(IncomingMessage message, string? command, CancellationToken token)
    {
        if (command == ChatControl.Platforms)
            return "Messaging reconnect controls are available only to the local operator.";
        if (message.Voice != null && adapter is TelegramAdapter telegram)
        {
            try
            {
                var transcribed = await telegram.TranscribeAsync(message, token, isPaused).ConfigureAwait(false);
                if (transcribed == null) return MessagingHost.PausedReply;
                message = transcribed;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                token.ThrowIfCancellationRequested();
                log?.Invoke("Telegram voice note unavailable. Check the recording and transcription settings.");
                return "I couldn't transcribe this voice note. Please send your message as text.";
            }
            return await RespondAsync(message, token).ConfigureAwait(false);
        }

        switch (command)
        {
            case ChatControl.Help:
                return ChatControl.HelpText;
            case ChatControl.WhoAmI:
                return ChatControl.Identity(message, Paused, usage != null, control != null);
            case ChatControl.Mute:
            case ChatControl.Footer:
                // Only freshly admitted commands may change preferences.
                return "Please send the command again to change your preferences.";
            case ChatControl.Status:
                if (Paused) return "Connected. Hermes is paused.";
                return ledger.GetRoute(message.ScopeId) == null ? "Connected. Send a message to start a chat." : "Connected to your current chat.";
            case ChatControl.Usage:
                if (ledger.GetRoute(message.ScopeId) is not { } session)
                    return "No usage recorded for this chat yet.";
                if (usage == null)
                    return "Usage is unavailable for this chat.";
                try { return ChatControl.Format(await usage(session, message, token).ConfigureAwait(false)); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    token.ThrowIfCancellationRequested();
                    return "Usage is unavailable for this chat.";
                }
            case ChatControl.Stop:
                return ChatControl.Idle;
            case ChatControl.Invalid:
                return "Send a command by itself. Use /help for the available commands.";
            default:
                return await RespondAsync(message, token).ConfigureAwait(false);
        }
    }

    private async Task<string> RespondAsync(IncomingMessage message, CancellationToken token)
    {
        if (Paused) return MessagingHost.PausedReply;
        string? session = ledger.GetRoute(message.ScopeId);
        if (session == null)
        {
            session = await createConversation(message, token).ConfigureAwait(false);
            ArgumentException.ThrowIfNullOrWhiteSpace(session);
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (Paused) return MessagingHost.PausedReply;
                ledger.Bind(message.ScopeId, session);
            }
        }
        token.ThrowIfCancellationRequested();
        if (Paused) return MessagingHost.PausedReply;
        long started = Stopwatch.GetTimestamp();
        string reply = await respond(session, message, token).ConfigureAwait(false);
        return ChatControl.WithFooter(message, reply, started);
    }
}
