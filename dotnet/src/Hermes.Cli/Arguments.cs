using System.Globalization;

namespace Hermes.Cli;

internal sealed class Arguments
{
    private static readonly Dictionary<string, string> Aliases = new()
    {
        ["-h"] = "help", ["-V"] = "version", ["-q"] = "query", ["-Q"] = "quiet", ["-m"] = "model",
        ["-z"] = "oneshot", ["-r"] = "resume", ["-c"] = "continue", ["-p"] = "profile", ["-s"] = "skills",
        ["-y"] = "yes", ["-v"] = "verbose", ["-k"] = "keep", ["-o"] = "output", ["--in"] = "workspace", ["--image"] = "attach",
        ["--file"] = "attach", ["--session"] = "resume", ["--api-mode"] = "protocol", ["--effort"] = "reasoning",
        ["--key-env"] = "key-variable", ["--timezone"] = "zone", ["--cwd"] = "workspace",
        ["--roles"] = "role-filter", ["--around"] = "around-message-id", ["--exclude"] = "exclude-session-id"
    };
    private static readonly HashSet<string> Flags =
    [
        "help", "version", "quiet", "verbose", "json", "yes", "no-stream", "interactive", "new", "wait", "all", "use",
        "read-only", "chat-only", "vision", "no-vision", "archived", "restore-workspace", "start", "recover",
        "unread", "include-memory", "play", "no-color", "force-color", "allow-delegation", "allow-background",
        "paused", "catch-up", "create-if-missing", "gateway", "no-project-files", "triage",
        "apply", "no-provider", "no-identity", "no-memory", "no-skills", "no-sessions",
        "preview", "keep-unreasoned", "include-reasoning", "dry-run", "skip-missed", "run-now", "local-only", "portal", "include-lineage"
    ];
    private static readonly HashSet<string> Values =
    [
        "project", "folder", "label", "primary", "slug",
        "reveal", "width", "height", "fps", "routine", "offset", "days", "keep",
        "home", "profile", "model", "query", "query-file", "attach", "skills", "resume", "provider", "base-url",
        "key-variable", "protocol", "workspace", "format", "access", "reasoning", "context-window", "output-tokens",
        "max-turns", "run-budget", "name", "target", "category", "description", "limit", "through", "schedule", "prompt",
        "zone", "repeat", "grace", "port", "origin", "executable", "gateway-profile", "ssh", "remote-hermes", "input", "output",
        "status", "assignee", "tenant", "priority", "parent", "title", "body", "reason", "idempotency-key", "group-profiles",
        "voice", "language", "speed", "audio-format", "instructions", "from", "jitter-seconds", "deliver", "webhooks", "source", "remote", "a2a", "revision", "page", "size",
        "batch-size", "max-samples", "target-max-tokens", "summary-target-tokens", "protect-last-n-turns",
        "session-id", "around-message-id", "window", "role-filter", "after", "before", "sort", "detail", "exclude-session-id",
        "admission", "source-home"
    ];

    private readonly Dictionary<string, List<string>> _options = new(StringComparer.Ordinal);
    private readonly List<string> _positionals = [];

    public string Command => _positionals.FirstOrDefault()?.ToLowerInvariant() ?? "chat";
    public string Action => _positionals.ElementAtOrDefault(1)?.ToLowerInvariant() ?? "";
    public string? Get(string name) => _options.GetValueOrDefault(name)?.FirstOrDefault();
    public IEnumerable<string> Keys => _options.Keys;
    public bool Has(string name) => _options.ContainsKey(name);
    public IReadOnlyList<string> All(string name) => _options.GetValueOrDefault(name) ?? [];
    public string? At(int index) => _positionals.ElementAtOrDefault(index);
    public string Join(int index) => string.Join(" ", _positionals.Skip(index));
    public string Require(int index, string hint) => At(index) is { Length: > 0 } value ? value : throw new ArgumentException(hint);
    public int? Number(string name) => Get(name) is not { } raw ? null :
        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value :
        throw new ArgumentException($"--{name} requires a positive integer.");
    public bool StreamJson => Get("format") == "stream-json";
    public bool GatewayDiscard => Command is "sessions" or "session" && Action == "discard";
    public bool GatewayActivity => Command == "gateway" && Action is "inbox" or "read" or "unread" or "todos" or "plan" or "controls" or "agents" or "tasks";
    public bool Json => Has("json") || Get("format") == "json";
    public bool Quiet => Has("quiet") || Json || StreamJson;
    public string? Resume => Get("resume") ?? Get("continue");
    public bool ContinueLatest { get; private set; }

    public static Arguments Parse(string[] args)
    {
        var result = new Arguments();
        for (int i = 0; i < args.Length; i++)
        {
            string item = args[i];
            if (item == "--")
            {
                result._positionals.AddRange(args[(i + 1)..]);
                break;
            }
            if (!item.StartsWith('-') || item == "-")
            {
                result._positionals.Add(item);
                continue;
            }

            var parts = item.Split('=', 2);
            string key = Aliases.GetValueOrDefault(parts[0]) ??
                (parts[0].StartsWith("--", StringComparison.Ordinal) ? parts[0][2..] : "");
            bool bundle = result.Command == "bundles" && result.Action == "create";
            if (result.Command == "worktree" && item == "-n") key = "dry-run";
            if (bundle)
                key = parts[0] switch { "-s" => "skill", "-d" => "description", "-i" => "instruction", "-f" => "force", _ => key };
            bool nextIsValue = i + 1 < args.Length && (!args[i + 1].StartsWith('-') || args[i + 1] == "-");
            switch (key)
            {
                case "primary" when result.Action == "add-folder" && parts.Length == 1:
                case "resume" when result.Action == "generate" && parts.Length == 1 && !nextIsValue:
                    result.Put(key, "");
                    break;
                case "continue":
                    result.ContinueLatest = parts.Length == 1 && !nextIsValue;
                    result.Put(key, parts.Length == 2 ? parts[1] : nextIsValue ? args[++i] : "latest");
                    break;
                case "oneshot":
                    result.Put(key, "");
                    if (parts.Length == 2 || nextIsValue)
                        result.Put("query", parts.Length == 2 ? parts[1] : args[++i]);
                    break;
                default:
                    if ((Flags.Contains(key) || bundle && key == "force") && parts.Length == 1)
                        result.Put(key, "");
                    else if (Values.Contains(key) || bundle && key is "skill" or "instruction")
                    {
                        if (parts.Length == 1 && !nextIsValue)
                            throw new ArgumentException($"--{key} needs a value. Use --{key}=VALUE for a leading dash.");
                        result.Put(key, parts.Length == 2 ? parts[1] : args[++i]);
                    }
                    else
                        throw new ArgumentException($"Unknown option {parts[0]}. Run hermes-dotnet --help.");
                    break;
            }
        }

        if (result.Command is "sessions" or "session" && result.Action == "context")
            result._positionals.RemoveAt(0);
        if ((result.Has("preview") || result.Has("keep")) &&
            !(result.Command is "sessions" or "session" && result.Action is "compact" or "compress"))
            throw new ArgumentException("Use --preview or --keep with sessions compress.");
        if (result.Has("days") && result.Command != "insights")
            throw new ArgumentException("Use --days with insights.");
        if (result.Command == "inbox")
            result._positionals.Insert(0, "routines");
        if (result.Command is not ("journey" or "learning" or "memory-graph") &&
            new[] { "reveal", "width", "height", "fps", "no-color", "force-color", "play", "include-memory" }.Any(result.Has))
            throw new ArgumentException("Use timeline options with journey.");
        if (!(result.Command is "routines" or "cron" && result.Action is "inbox" or "read" or "unread") &&
            (result.Has("unread") || result.Has("routine") || result.Has("offset")))
            throw new ArgumentException("Use inbox filters with routines inbox.");
        result.NormalizeProjectOptions();
        bool chat = result.Command is "chat" or "ask" || result.Command == "gateway" && result.Action is "" or "chat";
        if (result.Has("create-if-missing") && (!chat || !result.Has("continue") || result.ContinueLatest))
            throw new ArgumentException("Use --create-if-missing with -c NAME.");
        if (chat)
        {
            result.Exclusive("resume", "continue", "name");
            if ((result.Resume ?? result.Get("name")) is { } selector && string.IsNullOrWhiteSpace(selector))
                throw new ArgumentException("Choose a nonempty session name or ID.");
            if ((result.Command == "gateway" || result.Has("gateway")) && (result.Has("name") || result.Has("create-if-missing")) &&
                (result.Has("workspace") || result.Has("model")))
                throw new ArgumentException("A named gateway conversation uses its owner's workspace and model.");
        }
        if (result.Command != "serve" && !(result.Command == "gateway" && result.Action == "run"))
        {
            if (result.Has("webhooks")) throw new ArgumentException("Use --webhooks FILE with serve or gateway run.");
            if (result.Has("a2a")) throw new ArgumentException("Use --a2a FILE with serve or gateway run.");
            if (result.Has("allow-delegation")) throw new ArgumentException("Use --allow-delegation with serve or gateway run.");
            if (result.Has("allow-background")) throw new ArgumentException("Use --allow-background with serve or gateway run.");
        }
        if (result.Has("allow-delegation") && !result.Has("workspace"))
            throw new ArgumentException("Use --allow-delegation with an explicit --workspace DIR.");
        if (result.Has("allow-background") && !result.Has("workspace"))
            throw new ArgumentException("Use --allow-background with an explicit --workspace DIR.");
        if (result.Has("source-home") && result.Command != "plugins")
            throw new ArgumentException("Use --source-home DIR only with plugins.");
        if (result.Has("source") && result.Command is not ("migrate" or "insights") &&
            !(result.Command == "skills" && result.Action is "browse" or "search" or "hub"))
            throw new ArgumentException("Use --source with insights, migrate, skills browse or skills search.");
        if (result.Has("revision") && !(result.Command == "skills" && result.Action == "install"))
            throw new ArgumentException("Use --revision with skills install.");
        if ((result.Has("page") || result.Has("size")) && !(result.Command == "skills" && result.Action is "browse" or "hub"))
            throw new ArgumentException("Use --page and --size with skills browse.");
        if ((result.Has("new") || result.Has("wait")) && result.Command is not ("desktop" or "gui"))
            throw new ArgumentException("Use --new and --wait with desktop.");
        if (result.GatewayDiscard || result.Has("admission"))
            result.ValidateDiscard();
        result.ValidateSshGateway();
        if (result.Has("remote"))
        {
            if (!(result.GatewayActivity || result.GatewayDiscard ||
                result.Command == "gateway" && result.Action is "discover" or "status" or "list" or "sessions" or "history" or "show" or "context" or "chat" or "" ||
                result.Command is "ask" or "chat" && result.Has("gateway")))
                throw new ArgumentException("Use --remote URL with gateway discover, list, context, inbox, read, unread, todos, controls, agents or chat.");
            foreach (var option in new[] { "origin", "port", "executable", "gateway-profile", "start", "recover" })
                result.Exclusive("remote", option);
        }
        result.Exclusive("no-color", "force-color");
        result.Exclusive("apply", "dry-run", "preview");
        result.Exclusive("query", "query-file");
        result.Exclusive("catch-up", "skip-missed");
        result.Exclusive("schedule", "run-now");
        result.Exclusive("resume", "continue", "session-id");
        result.Exclusive("vision", "no-vision");
        result.Exclusive("chat-only", "read-only", "access");
        result.Exclusive("interactive", "oneshot");
        result.Exclusive("interactive", "json");
        if (result.StreamJson && (result.Has("interactive") || result.Has("json")))
            throw new ArgumentException("Use --format stream-json on a single query without --interactive or --json.");
        return result;
    }

    private void ValidateDiscard()
    {
        const string usage = "Use sessions discard SESSION_ID --gateway --admission ADMISSION_ID in an attended terminal.";
        if (!GatewayDiscard || !Has("gateway") || !TerminalText.ValidId(At(2)) || At(3) != null ||
            !TerminalText.ValidId(Get("admission")) || Has("executable") && string.IsNullOrWhiteSpace(Get("executable")))
            throw new ArgumentException(usage);
        foreach (var key in Keys)
            if (key is not ("gateway" or "admission" or "home" or "profile" or "executable" or "gateway-profile" or
                "ssh" or "remote-hermes" or "remote" or "origin" or "port" or "help" or "version"))
                throw new ArgumentException(usage);
    }

    private void ValidateSshGateway()
    {
        if (!Has("ssh"))
        {
            if (Has("remote-hermes"))
                throw new ArgumentException("Use --remote-hermes with --ssh TARGET.");
            return;
        }

        bool alias = Command is "ask" or "chat" && Has("gateway");
        bool chat = alias || Command == "gateway" && Action is "" or "chat";
        if (!alias && !GatewayActivity && !GatewayDiscard && !(Command == "gateway" && Action is "" or "chat" or "status" or "list" or "sessions" or "show" or "history" or "context"))
            throw new ArgumentException("Use --ssh TARGET with gateway status, list, show, context, inbox, read, unread, todos, controls, agents or chat.");
        foreach (var key in Keys)
        {
            if (key is "ssh" or "remote-hermes" or "gateway-profile" or "port" or "start" or
                "profile" or "home" or "help" or "version" or "quiet" or "verbose" or "json" or "format")
                continue;
            if (alias && key == "gateway")
                continue;
            if (GatewayDiscard && key is "gateway" or "admission")
                continue;
            if (GatewayActivity && Action == "inbox" && key == "limit")
                continue;
            if (chat && key is "oneshot" or "query" or "query-file" or "attach" or "resume" or "continue" or
                "model" or "workspace" or "run-budget" or "no-stream" or "interactive" or "name" or "create-if-missing")
                continue;
            throw new ArgumentException($"--{key} cannot be used with this SSH gateway command.");
        }

        foreach (var key in new[] { "resume", "continue", "workspace", "model" })
            if (Get(key) is { } value && string.IsNullOrWhiteSpace(value))
                throw new ArgumentException($"--{key} needs a nonempty value.");

        if (chat)
        {
            if (Resume != null && (Has("workspace") || Has("model")))
                throw new ArgumentException("Select the workspace and model when opening a new gateway session.");
            return;
        }
        if (Get("format") is not (null or "text" or "json"))
            throw new ArgumentException("Use text or JSON for gateway reports.");
        if (Action == "status" && At(2) != null)
            throw new ArgumentException("Gateway status does not take a session ID.");
        if (Action is "context" or "show" or "history" && (string.IsNullOrWhiteSpace(At(2)) || At(3) != null))
            throw new ArgumentException("Supply exactly one session ID.");
    }

    private void NormalizeProjectOptions()
    {
        if (Command is "project" or "projects" && Action == "chat")
        {
            Put("project", Require(2, "Use project chat ID [--folder PATH]."));
            _positionals.RemoveRange(0, 3);
            _positionals.Insert(0, "chat");
        }

        bool management = Command is "project" or "projects";
        if (Has("project"))
        {
            Exclusive("project", "workspace");
            if (Has("gateway") || !(Command is "chat" or "ask" or "tools" ||
                Command is "session" or "sessions" && Action is "new" or "create"))
                throw new ArgumentException("Use --project ID with local chat, ask, tools or sessions new.");
        }
        Exclusive("folder", "label");
        bool choose = Has("project") || management && Action == "use";
        if (Has("folder") && !choose || Has("label") && !choose && !(management && Action is "add-folder" or "label"))
            throw new ArgumentException("Choose a project before selecting a member folder.");
        if (Has("all") && !management && Command is not ("context" or "pause" or "resume") && !(Command is "routines" or "cron" && Action == "read"))
            throw new ArgumentException("Use --all with pause, resume, context, project list or routines read.");
        if (!management && (Has("primary") || Has("slug") || Has("use")))
            throw new ArgumentException("Use project options with the project command.");
    }

    private void Exclusive(params string[] names)
    {
        if (names.Count(Has) > 1)
            throw new ArgumentException("Use only one of " + string.Join(", ", names.Select(n => "--" + n)) + ".");
    }

    private void Put(string name, string value)
    {
        if (!_options.TryGetValue(name, out var values))
            _options[name] = values = [];
        else if (name is not ("attach" or "skill" or "skills" or "parent" or "exclude-session-id"))
            throw new ArgumentException($"--{name} was specified twice.");
        values.Add(value);
    }
}
