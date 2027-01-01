using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Portal;
using Hermes.Runtime;

namespace Hermes.Cli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.InputEncoding = new UTF8Encoding(false);
        using var stopping = new CancellationTokenSource();
        var app = new CliApplication(Console.In, Console.Out, Console.Error, !Console.IsInputRedirected);
        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            if (stopping.IsCancellationRequested)
                return;
            e.Cancel = true;
            if (!app.Interrupt())
                stopping.Cancel();
        }

        Console.CancelKeyPress += Cancel;
        try { return await app.RunAsync(args, stopping.Token); }
        finally { Console.CancelKeyPress -= Cancel; }
    }
}

public sealed partial class CliApplication(
    TextReader input,
    TextWriter output,
    TextWriter diagnostics,
    bool terminal = false,
    Func<ProviderOptions, IChatProvider>? createProvider = null,
    Func<NousPortal>? createPortal = null, IReportChannels? reports = null)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly Lock _turnLock = new();
    private CancellationTokenSource? _turn;
    private Task<string?>? _pendingLine;
    private Arguments _args = null!;
    private AgentHost _host = null!;
    private bool CanAsk => terminal && !_args.Quiet;
    private static string Version => HermesDiagnostics.Version;

    public bool Interrupt()
    {
        lock (_turnLock)
        {
            if (_turn == null || _turn.IsCancellationRequested)
                return false;
            _turn.Cancel();
            return true;
        }
    }

    public async Task<int> RunAsync(string[] args, CancellationToken token = default)
    {
        try
        {
            if (args.Any(HasLiveInvitation)) throw new ArgumentException(InvitationRefusal);
            try { _args = Arguments.Parse(args); }
            catch (ArgumentException) when (LooksLikeModelHub(args)) { throw new ArgumentException(ModelHubUsage); }
            _seenBundles.Clear();
            if (_args.Has("help") || _args.Command == "help")
            {
                output.WriteLine(Help);
                return 0;
            }
            if (_args.Has("version") || _args.Command == "version")
            {
                output.WriteLine("Hermes .NET " + Version);
                return 0;
            }

            if (_args.Command == "codex")
                return await CodexAsync(token);
            if (_args.Command == "worktree" && !LocalTerminal)
                throw new ArgumentException(WorktreeRefusal);
            if (_args.Has("portal"))
            {
                if (!CanAsk || diagnostics == Console.Error && Console.IsErrorRedirected ||
                    _args.Command is not ("chat" or "ask" or "models") || _args.Has("gateway"))
                    throw new ArgumentException("Use --portal with chat, ask or models in an interactive terminal.");
                if (_args.Has("provider") || _args.Has("base-url") || _args.Has("key-variable") || _args.Has("protocol"))
                    throw new ArgumentException("--portal selects the Nous endpoint and cannot be combined with provider overrides.");
                if (_args.Command is "chat" or "ask")
                    GuardBillingControl(_args.Get("query") ?? _args.Join(1));
            }
            if (_args.Command == "local")
                return await LocalModelsAsync(token);
            if (_args.Command is "pause" or "resume")
                return PauseCommand();
            if (_args.Command is "desktop" or "gui")
                return await DesktopAsync(token);
            if (_args.Command is "backup" or "restore")
                return Backup(token);
            if (_args.Command == "migrate")
                return Migrate(token);
            if (_args.Command == "plugins")
                return Plugins(token);
            if (_args.Command == "gateway" && _args.Action == "attach")
                return await AttachAsync(token);

            string defaultProfile = _args.Command == "serve" || (_args.Command == "gateway" && _args.Action == "run")
                ? "api" : "default";
            var profile = new Profile(_args.Get("home"), _args.Get("profile") ?? defaultProfile);
            using var host = new AgentHost(profile, createProvider, reports, createPortal?.Invoke());
            _host = host;
            if (_args.Command is not ("config" or "setup" or "model" or "profiles" or "profile" or "project" or "projects" or "transcribe" or "stt" or "speak" or "tts"))
                host.ConfigureTemporary(WithOverrides(host.Settings));
            if (_args.Has("portal"))
            {
                if (_args.Command != "models") host.Pause.EnsureRunning();
                if (_args.Command != "models" && !_args.Has("model") && !NousPortal.IsInferenceEndpoint(host.Settings.BaseUrl))
                    throw new ArgumentException("Select a Nous model with --model ID, or list available IDs with models --portal.");
                host.ConfigureTemporary(host.Settings with
                {
                    Protocol = ProviderKind.ChatCompletions, KeyVariable = "", BaseUrl = NousPortal.InferenceBaseUrl
                }, temporaryKey: "");
                await host.Portal.SignInAsync(code =>
                {
                    diagnostics.WriteLine($"Open {code.VerificationUri} and enter {code.UserCode} by {code.ExpiresAt.LocalDateTime:t}.");
                    diagnostics.WriteLine("Only approve this sign-in for your own terminal. Press Ctrl+C to cancel.");
                    diagnostics.Flush();
                }, token);
            }
            return await DispatchAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            diagnostics.WriteLine("Hermes — " + SafeError(ex));
            return ex is ArgumentException or FormatException or JsonException ? 2 : 1;
        }
        finally
        {
            _editor?.Dispose();
            _editor = null;
            _displaySurface = null;
            _display = new();
            _toolProgress = new();
            RecordInput(null, null);
        }
    }

    private Task<int> DispatchAsync(CancellationToken token) => _args.Command switch
    {
        "chat" or "ask" when _args.Has("gateway") => GatewayAsync(token),
        "sessions" or "session" when _args.GatewayDiscard => GatewayAsync(token),
        "chat" or "ask" => ChatAsync(token),
        "batch" when _args.Action == "generate" => GenerateTrajectoriesAsync(token),
        "batch" => BatchAsync(token),
        "trajectory" or "trajectories" => TrajectoriesAsync(token),
        "transcribe" or "stt" => SpeechAsync(false, token),
        "speak" or "tts" => SpeechAsync(true, token),
        "setup" or "config" or "model" or "models" or "profile" or "profiles" or "status" or "doctor" => SettingsAsync(token),
        "sessions" or "session" or "history" or "search" or "export" or "import" => SessionsAsync(token),
        "memory" or "skills" or "tools" or "mcp" => LibraryAsync(token),
        "bundles" => BundlesAsync(token),
        "curator" => CuratorAsync(token),
        "autoprune" => AutopruneAsync(token),
        "moa" => MixtureCommandAsync(token),
        "worktree" => WorktreeAsync(token),
        "routines" or "cron" => RoutinesAsync(token),
        "kanban" or "board" when _args.Action == "run" => RunTaskAsync(token),
        "kanban" or "board" => Task.FromResult(BoardCommand()),
        "usage" => Task.FromResult(Usage()),
        "context" => Task.FromResult(ContextCommand(token)),
        "insights" => Task.FromResult(InsightsCommand(_args, token)),
        "journey" or "learning" or "memory-graph" => JourneyAsync(token),
        "project" or "projects" => Task.FromResult(ProjectCommand()),
        "images" => ImagesAsync(token),
        "gateway" when _args.Action == "run" => ServeAsync(token),
        "gateway" => GatewayAsync(token),
        "serve" => ServeAsync(token),
        "platforms" => PlatformsAsync(token),
        "messaging" => MessagingAsync(token),
        "acp" => new AcpServer(_host, input, output, _args.Get("workspace") is { } path ? Workspace(path) : null).RunAsync(token),
        _ => throw new ArgumentException("Unknown command. Run hermes-dotnet --help or use -z for a single question.")
    };

    private int Print(object data, string text)
    {
        if (_args.Json)
            Emit(data);
        else if (text.Length != 0)
            output.WriteLine(Clean(text));
        return 0;
    }

    private void Emit(object value)
    {
        output.WriteLine(JsonSerializer.Serialize(value, Json));
        output.Flush();
    }

    private static string SafeError(Exception error)
    {
        string message = error switch
        {
            JsonException => "Invalid JSON input.",
            OperationCanceledException => "The operation was interrupted or timed out.",
            _ => error.Message
        };
        return Clean(SecretRedactor.Redact(message));
    }

    // Terminal responses can contain untrusted control sequences from tools, files or remote models.
    private static string Clean(string text) => text.Any(IsUnsafe)
        ? string.Concat(text.Where(c => !IsUnsafe(c))) : text;

    private static bool IsUnsafe(char c) => char.IsControl(c) && c is not ('\t' or '\n');

    private async Task<bool> ConfirmAsync(string warning, CancellationToken token)
    {
        if (_args.Has("yes"))
            return true;
        if (!CanAsk)
            throw new ArgumentException(warning + " Use --yes to confirm.");
        return await ConfirmOnceAsync(warning, token);
    }

    private async Task<bool> ConfirmOnceAsync(string question, CancellationToken token)
    {
        if (!CanAsk)
            return false;
        diagnostics.Write(Clean(question) + " [y/N] ");
        diagnostics.Flush();
        string? value = await ReadLineAsync(token);
        return value?.Trim().ToLowerInvariant() is "y" or "yes";
    }

    private Task<bool> ApproveAsync(ApprovalRequest request, CancellationToken token) =>
        ConfirmOnceAsync($"\n{request.ToolName} — {request.Description}\n{request.Details}\nAllow once?", token);

    private async Task<string?> AskAsync(Question question, CancellationToken token)
    {
        if (!CanAsk)
            return null;
        diagnostics.WriteLine(Clean(question.Text));
        for (int i = 0; i < question.Choices.Count; i++)
            diagnostics.WriteLine($"{i + 1}. {Clean(question.Choices[i])}");
        diagnostics.Write(question.Multiple ? "Answer or numbers separated by commas › " : "Answer › ");
        diagnostics.Flush();
        string? answer = await ReadLineAsync(token);
        if (string.IsNullOrWhiteSpace(answer))
            return null;
        var parts = answer.Split(',', StringSplitOptions.TrimEntries);
        if ((parts.Length == 1 || question.Multiple) &&
            parts.All(p => int.TryParse(p, out int n) && n > 0 && n <= question.Choices.Count))
            return string.Join(", ", parts.Select(p => question.Choices[int.Parse(p) - 1]));
        return answer;
    }

    private async Task<string?> ReadLineAsync(CancellationToken token, bool prompt = false)
    {
        token.ThrowIfCancellationRequested();
        if (_editor != null)
        {
            diagnostics.WriteLine();
            return await _editor.ReadAsync(token, "ask");
        }
        // Console.In wraps a synchronous terminal reader on several platforms.
        if (ReferenceEquals(input, Console.In))
        {
            _pendingLine ??= Task.Run(input.ReadLine);
            string? line = await _pendingLine.WaitAsync(token);
            _pendingLine = null;
            return SafeLine(line);
        }
        return SafeLine(await input.ReadLineAsync(token));

        string? SafeLine(string? line)
        {
            if (prompt || !HasLiveInvitation(line)) return line;
            diagnostics.WriteLine(InvitationRefusal);
            return null;
        }
    }

    private static string Workspace(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string absolute = Path.GetFullPath(path);
        if (!Directory.Exists(absolute))
            throw new DirectoryNotFoundException("Workspace directory does not exist.");
        return absolute;
    }

    private const string Help = """
        Hermes .NET — native agent and terminal client

        hermes-dotnet [--home ROOT] [-p PROFILE] COMMAND [OPTIONS]
        hermes-dotnet                           Start an interactive conversation
        hermes-dotnet -z "question"              Answer once and exit
        hermes-dotnet chat -q "question"         Start with a prompt, or answer once in a pipe
        hermes-dotnet chat --query-file PATH     Read a UTF-8 prompt, using - for stdin
        hermes-dotnet pause [--reason TEXT] [--all]   Hold new work for this profile or home
        hermes-dotnet pause status              Show both pause settings
        hermes-dotnet resume [--all]            Lift the selected pause
        hermes-dotnet desktop [--session ID | --new [--workspace DIR] [--model ID]]
                                [--dry-run | --wait]
        hermes-dotnet batch [--input FILE]      Process one prompt or JSON object per line
        trajectory export ID --output FILE       Save an explicit ShareGPT training record
        trajectory generate --input FILE --output DIR [--resume] [--keep-unreasoned]
        trajectory compress --input FILE --output FILE [--target-max-tokens N] [--dry-run]
          See docs/Trajectories.md before exporting, generating or summarizing research data.

        transcribe AUDIO [--output FILE]        Transcribe a recording
        speak TEXT --output FILE                Save synthesized speech
        images [list|export ID FILE|delete ID]  Manage locally generated images
        setup --provider NAME --model ID        Configure a profile
        model [ID|pick] | models | doctor            Choose, discover or inspect the current route
        codex status|login|logout --executable PATH  Review an isolated Codex account action
        codex chat --executable PATH --model ID      Start a fresh attended text-only Codex chat
        local catalog [--json]                  Compare the offline GGUF catalog and native CPU fits
        local search "QUERY"                    Review a public Hugging Face model search
        local remote OWNER/REPO                 Review public GGUF builds and file sizes
        local download OWNER/REPO PATH.gguf     Review and stage a build (first part for a split)
        local stage FILE.gguf                   Review and copy an existing standalone model
        local merge FIRST_PART                  Review all local GGUF parts and assemble a private copy
        local verify FILE.gguf [--json]         Check one staged profile copy against its SHA-256
        local list [--json]                     List staged files in this private profile
        local inspect FILE.gguf [--json]         Inspect GGUF metadata and estimated CPU memory
        local chat FILE.gguf --executable PATH   Approve a private chat with a trusted llama-server
          Both accept --context-window N. Local chat also accepts --output-tokens N.
        config [show|get KEY|set KEY VALUE]     Read and update preferences
        config set code JSON | config unset code  Enable or disable approved local Python runs
        profiles [list|create NAME]             Manage isolated agent profiles
        project list [--all] | show ID          Inspect named workspaces
        project create NAME [DIR ...] [--primary PATH] [--slug SLUG] [--use]
        project [edit|rename|add-folder|remove-folder|set-primary|label|archive|restore] ID
        project use [ID] [--folder PATH]        Set or clear the profile's default workspace
        project sessions ID [QUERY]             Find conversations across member folders
        project chat ID [--folder PATH]         Start a chat without changing the default
        backup FILE.zip [--apply]               Preview or export a private, unencrypted archive
        restore FILE.zip --name NAME [--apply]  Preview or restore into a new profile
        migrate SOURCE --name NAME [--apply]    Preview or import a Python Hermes home
        migrate openclaw|claude-code|codex|cursor SOURCE --name NAME [--apply]
        sessions [list|show|new|rename|pin|unpin|archive|restore|branch|delete|compress]
        sessions search WORDS                   Find conversations
        sessions model ID [--model MODEL]       Review or switch this chat's provider and model
        sessions plan ID                        Show the saved task list
        sessions agents ID [tail WORKER]        Inspect stored worker outcomes in a private chat
        sessions recover-legacy [interrupt]     Review operations left by older clients
        sessions discard ID --gateway --admission ADMISSION_ID
                                               Review a lost gateway turn without replay
        sessions goal ID [pause]                Inspect or pause a foreground goal
        sessions loop ID [pause]                Inspect or pause recurring checks
        sessions recall [QUERY]                 Browse, filter or inspect past conversations
          --session-id ID --around-message-id N --window N --role-filter user,assistant,tool
          --after DATE --before DATE --sort newest|oldest --detail adaptive|full --limit N
          --exclude-session-id ID --include-lineage
        journey [list] [--include-memory] [--reveal 0..1] [--play] [--json]
        sessions compress ID [--preview] [here N | --keep N | FOCUS]
        context ID [--all] [--json]             Estimate the active prompt and remaining capacity
        insights [--days N] [--source native]   Show recent message, tool and model activity
        usage [--from DATE] [--through DATE]     Token totals by UTC day, model and session
        sessions export ID [--format json|md|trajectory] [--output FILE]
        sessions import FILE | sessions import-hermes STATE.DB [ID]
        skills [list|show|create|import|export|delete]
        bundles [list|show NAME|reload]         Inspect this profile's skill bundles
        plugins [list] [--source-home DIR]     Inspect Python plugin settings without loading code
        bundles create NAME [--skill NAME]... [--description TEXT] [--instruction TEXT] [--force]
        bundles delete NAME                     Review the exact YAML before removing a bundle
        curator [status|run [--dry-run]|dry-run|list-archived] [--json]
        curator pause|resume|recover            Review a single policy change
        curator pin|unpin|archive NAME          Review one skill in this profile
        curator restore ARCHIVE_ID              Restore one reviewed archive
        autoprune [status] [--json]              Inspect this profile's history retention
        autoprune on|off|later                   Review one choice in an interactive terminal
        moa setup|status|clear                  Review this profile's one-turn mixture routes
        worktree list|audit [ID]                Inspect a selected local checkout (--workspace DIR)
        worktree new NAME                       Review a locked, detached checkout
        worktree prune --dry-run                Registry preview only, no removal
        skills browse [--page N --size N]      Browse the local official catalog
        skills search QUERY [--category NAME]   Find optional skills offline
        skills refresh                          Download current catalog metadata
        skills inspect ID                       Download and preview the skill at a stable revision
        skills install ID [--apply --revision SHA]  Confirm interactively or pin the reviewed revision
        skills import SOURCE [--apply]          Preview or install a local skill package
        skills export NAME FILE [--apply]       Preview or create a .skill or .zip
        memory [list|add|patch|replace|remove]   Select --target memory or user
        tools | mcp list                        Inspect built-in or configured tools
        cron [list|add|update|pause|resume|run|cancel|history|delete|tick|watch|destinations]
          --repeat once|N|forever --jitter-seconds N --catch-up|--skip-missed
          --deliver ALIAS | --local-only         Choose a report destination on add or update
          cron resume ID [--run-now|--schedule "in 15m"]
        routines inbox [RUN_ID] [--unread] [--routine ID] [--status STATUS] [--query TEXT]
        routines read RUN_ID | routines unread RUN_ID | routines read --all [--routine ID]
        kanban [list|show|create|assign|comment|link|unlink|status|run]
        platforms [list|pause NAME|resume NAME] Control messaging reconnect attempts (docs/Platforms.md)
        messaging [status|run]                  Run configured messaging adapters (docs/Messaging.md)
        serve [--port 8642]                     Start the local HTTP and WebSocket API
          --webhooks FILE                        Enable signed incoming webhooks (docs/Webhooks.md)
          --a2a FILE                             Enable authenticated agent-to-agent requests
          --workspace DIR --allow-delegation     Offer approved read-only subagents to WebSocket chats
          --workspace DIR --allow-background     Offer background prompts and reviews in that workspace
          --group-profiles alpha,beta            Enable groups for two to six existing profiles
          Shared room text goes to each selected member’s configured provider and can incur charges.
          No memory, tools or profile history is shared.
        gateway [status|list|chat|attach|run]    Connect with --origin or --executable
        gateway context ID [--json]             Read the gateway session's context report
        gateway inbox [--limit N]               List the gateway's scheduled deliveries
        gateway read|unread ID                  Change a delivery's shared read state
        gateway todos|plan ID                   Show the gateway session's current plan
        gateway controls ID                     Inspect a connected goal, loop or heartbeat
        gateway agents ID [watch|status]        Inspect this chat's delegated workers
        gateway agents ID tail|transcript|stop WORKER
        gateway agents ID steer WORKER TEXT     Queue a note for the selected worker
        gateway [discover|list|chat] --remote URL
        gateway [status|list|show|context|chat] --ssh [USER@]HOST
          --gateway-profile NAME --port PORT --remote-hermes PATH --start
        acp                                     Start the editor protocol on stdio

        Chat options
          -r, --resume ID | -c, --continue [NAME]    Resume an existing chat
          --name TITLE                             Create a fresh named chat
          -c TITLE --create-if-missing              Open or create a named chat
          --project ID [--folder PATH | --label LABEL]  Choose one registered folder
          --in DIR | --workspace DIR                 Select the project folder
          -m MODEL --provider NAME --reasoning LEVEL Override the route for this invocation
          --base-url URL --protocol NAME --key-env NAME
          --portal                                  Sign in to Nous for this invocation
          -s, --skills NAME --attach PATH            Repeat for more skills or attachments
          --access ask|read-only|chat --max-turns N --run-budget SECONDS
          -Q, --quiet | --json | --format stream-json

        Type /help in a conversation for slash commands. See docs/CLI.md for examples.
        """;
}
