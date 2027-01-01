using System.Threading.Channels;
using Hermes.Speech;

namespace Hermes.Messaging;

/// <summary>Usage for the current conversation only. No account or provider details.</summary>
public sealed record MessagingUsage(long InputTokens, long OutputTokens, long CachedTokens = 0, long? Requests = null);

/// <summary>Starts only explicitly configured bots. All event and delivery content stays out of logs.</summary>
public static class MessagingHost
{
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
        MessagingControlHandler? control = null)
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
        await RunConfiguredAsync(settings, ledger, client, createConversation, respond, cancellationToken, log, localClient, speech, usage, control: control)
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
        MessagingControlHandler? control = null)
    {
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
            await RetryAsync(adapter, adapter.IdentifyAsync, token, log).ConfigureAwait(false);
            var pump = new MessagePump(ledger, adapter, createConversation, respond, log, usage, control);
            log?.Invoke(item.IsBridge ? $"{item.Platform} bridge connected." : $"{item.Platform} bot authenticated.");
            if (item.VoiceRoute != null)
                log?.Invoke("Telegram voice notes enabled. Allowed audio goes to the profile's transcription service.");
            await TogetherAsync([
                pump.RunAsync,
                ct => RetryAsync(adapter, inner => adapter.ListenAsync(pump.Offer, inner), ct, log, listen: true)
            ], token).ConfigureAwait(false);
        }), cancellationToken).ConfigureAwait(false);
    }

    private static async Task RetryAsync(PlatformAdapter adapter, Func<CancellationToken, Task> action,
        CancellationToken token, Action<string>? log, bool listen = false)
    {
        int seconds = 2;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            long started = Environment.TickCount64;
            try
            {
                await action(token).ConfigureAwait(false);
                if (!listen)
                    return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
            catch (ConfigurationFailure)
            {
                throw new InvalidOperationException($"Check the {adapter.Settings.Platform} bot credentials, permissions and listener settings.");
            }
            catch (Exception ex) when (PlatformAdapter.IsTransportError(ex))
            {
                // Transport exceptions can include a bot token or signed socket URL.
            }
            token.ThrowIfCancellationRequested();
            if (Environment.TickCount64 - started > 60_000)
                seconds = 2;
            log?.Invoke($"{adapter.Settings.Platform} disconnected. Retrying in {seconds} seconds.");
            await Task.Delay(TimeSpan.FromSeconds(seconds), token).ConfigureAwait(false);
            seconds = Math.Min(60, seconds * 2);
        }
    }

    internal static async Task TogetherAsync(IEnumerable<Func<CancellationToken, Task>> actions, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var tasks = actions.Select(action => action(stop.Token)).ToArray();
        var first = await Task.WhenAny(tasks).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch when (first.IsFaulted || first.IsCanceled) { await first.ConfigureAwait(false); }
    }
}

internal sealed class MessagePump(
    MessageLedger ledger,
    PlatformAdapter adapter,
    Func<IncomingMessage, CancellationToken, Task<string>> createConversation,
    Func<string, IncomingMessage, CancellationToken, Task<string>> respond,
    Action<string>? log = null,
    Func<string, IncomingMessage, CancellationToken, Task<MessagingUsage>>? usage = null,
    MessagingControlHandler? control = null)
{
    private const int ParallelRoutes = 4;
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(ParallelRoutes);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Turn> _active = new(StringComparer.Ordinal);

    private sealed class Turn(CancellationToken host)
    {
        internal CancellationTokenSource Source { get; } = CancellationTokenSource.CreateLinkedTokenSource(host);
        internal Task? Cancellation { get; private set; }
        internal void Stop() => Cancellation ??= Source.CancelAsync();
    }

    internal void Offer(IncomingMessage message)
    {
        if (!adapter.Settings.Permits(message, adapter.BotId))
            return;
        lock (_gate)
        {
            // Stop admission commits the receipt and withdraws older work in one
            // transaction. A replayed stop must never cancel a replacement turn.
            if (!ledger.Enqueue(message))
                return;
            if (ChatControl.Read(message) == ChatControl.Stop && _active.TryGetValue(message.ScopeId, out var current))
                current.Stop();
        }
        _wake.Writer.TryWrite(true);
    }

    internal Task RunAsync(CancellationToken token) =>
        MessagingHost.TogetherAsync(Enumerable.Repeat<Func<CancellationToken, Task>>(WorkerAsync, ParallelRoutes), token);

    private async Task WorkerAsync(CancellationToken token)
    {
        while (true)
        {
            await DrainAsync(token).ConfigureAwait(false);
            await _wake.Reader.ReadAsync(token).ConfigureAwait(false);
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
                _active.Add(lane, turn);
            }
            try { await ProcessAsync(item, turn.Source.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (turn.Source.IsCancellationRequested && !token.IsCancellationRequested)
            {
                // The admitting stop command already made this row terminal.
            }
            finally
            {
                lock (_gate) _active.Remove(lane);
                if (turn.Cancellation != null)
                    await turn.Cancellation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                turn.Source.Dispose();
            }
        }
    }

    private async Task ProcessAsync(MessageLedger.Work item, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var message = item.Message;
        // A queued event or reply may outlive its sender's permission.
        if (!adapter.Settings.Permits(message, adapter.BotId))
        {
            ledger.Finish(item.Id, "denied");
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
        try
        {
            message = message with { Personality = ledger.GetPersonality(message.ScopeId), Model = ledger.GetModel(message.ScopeId) };
            string? command = ChatControl.Read(message, out var request);
            if (request != null)
            {
                answer = control == null ? new("This command is unavailable for this chat.") :
                    await control(ledger.GetRoute(message.ScopeId), message, request, token).ConfigureAwait(false);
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
            log?.Invoke($"{message.Platform} turn failed. Check the selected model and profile.");
            answer = new("I couldn't complete this turn. Try again or use /new to start a fresh chat.");
        }
        token.ThrowIfCancellationRequested();
        if (!adapter.Settings.Permits(item.Message, adapter.BotId))
        {
            ledger.Finish(item.Id, "denied");
            return;
        }
        ledger.Ready(item.Id, answer.Reply, answer.SessionId, answer.Personality, answer.Model);
    }

    private async Task<string> AnswerAsync(IncomingMessage message, string? command, CancellationToken token)
    {
        if (message.Voice != null && adapter is TelegramAdapter telegram)
        {
            try { message = await telegram.TranscribeAsync(message, token).ConfigureAwait(false); }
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
            case ChatControl.Status:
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
        string? session = ledger.GetRoute(message.ScopeId);
        if (session == null)
        {
            session = await createConversation(message, token).ConfigureAwait(false);
            ArgumentException.ThrowIfNullOrWhiteSpace(session);
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                ledger.Bind(message.ScopeId, session);
            }
        }
        token.ThrowIfCancellationRequested();
        return await respond(session, message, token).ConfigureAwait(false);
    }
}
