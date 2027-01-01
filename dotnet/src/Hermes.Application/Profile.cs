using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Hermes.Code;
using Hermes.Images;
using Hermes.Runtime;
using Hermes.Speech;
using Hermes.Tools;

namespace Hermes.Application;

public sealed record ProviderPreset(string Name, ProviderKind Kind, string BaseUrl, string KeyVariable)
{
    public static IReadOnlyList<ProviderPreset> All { get; } =
    [
        new("Ollama", ProviderKind.ChatCompletions, "http://localhost:11434/v1", ""),
        new("LM Studio", ProviderKind.ChatCompletions, "http://localhost:1234/v1", ""),
        new("OpenRouter", ProviderKind.ChatCompletions, "https://openrouter.ai/api/v1", "OPENROUTER_API_KEY"),
        new("Anthropic", ProviderKind.Anthropic, "https://api.anthropic.com/v1", "ANTHROPIC_API_KEY"),
        new("OpenAI", ProviderKind.Responses, "https://api.openai.com/v1", "OPENAI_API_KEY"),
        new("DeepSeek", ProviderKind.ChatCompletions, "https://api.deepseek.com/v1", "DEEPSEEK_API_KEY"),
        new("Groq", ProviderKind.ChatCompletions, "https://api.groq.com/openai/v1", "GROQ_API_KEY"),
        new("Mistral", ProviderKind.ChatCompletions, "https://api.mistral.ai/v1", "MISTRAL_API_KEY"),
        new("Gemini", ProviderKind.ChatCompletions, "https://generativelanguage.googleapis.com/v1beta/openai", "GEMINI_API_KEY"),
        new("Nous", ProviderKind.ChatCompletions, "https://inference-api.nousresearch.com/v1", "NOUS_API_KEY"),
        new("xAI", ProviderKind.Responses, "https://api.x.ai/v1", "XAI_API_KEY"),
        new("Hugging Face", ProviderKind.ChatCompletions, "https://router.huggingface.co/v1", "HF_TOKEN"),
        new("NVIDIA", ProviderKind.ChatCompletions, "https://integrate.api.nvidia.com/v1", "NVIDIA_API_KEY"),
        new("DeepInfra", ProviderKind.ChatCompletions, "https://api.deepinfra.com/v1/openai", "DEEPINFRA_API_KEY"),
        new("Fireworks", ProviderKind.ChatCompletions, "https://api.fireworks.ai/inference/v1", "FIREWORKS_API_KEY"),
        new("Ollama Cloud", ProviderKind.ChatCompletions, "https://ollama.com/v1", "OLLAMA_API_KEY"),
        new("Novita", ProviderKind.ChatCompletions, "https://api.novita.ai/openai/v1", "NOVITA_API_KEY"),
        new("Arcee", ProviderKind.ChatCompletions, "https://api.arcee.ai/api/v1", "ARCEEAI_API_KEY"),
        new("Upstage", ProviderKind.ChatCompletions, "https://api.upstage.ai/v1", "UPSTAGE_API_KEY"),
        new("Nebius", ProviderKind.ChatCompletions, "https://api.tokenfactory.nebius.com/v1", "NEBIUS_API_KEY")
    ];

    public override string ToString() => Name;
}

public enum AccessMode { Ask, ReadOnly, Chat }
public enum Appearance { Dark, Light, System }
public enum ChatTypeface { Hermes, System, Mono }

public sealed record SubagentRoute(
    ProviderKind Protocol, string BaseUrl, string Model, string KeyVariable,
    int ContextWindow = 64000, int OutputTokens = 4096)
{
    public Preferences Settings() => new()
    {
        Protocol = Protocol, BaseUrl = BaseUrl, Model = Model, KeyVariable = KeyVariable,
        ContextWindow = ContextWindow, OutputTokens = OutputTokens
    };
}

public sealed record Preferences
{
    public static IReadOnlyList<string> Skins { get; } =
        ["nous", "nous-alt", "github", "catppuccin", "everforest", "solarized", "classic", "midnight", "ember", "mono", "noir", "cyberpunk", "slate"];
    public static IReadOnlyList<string> Accents { get; } =
        ["theme", "mono", "green", "cyan", "nous", "violet", "pink", "red", "orange"];
    public static IReadOnlyList<string> Artworks { get; } =
        ["ascend", "angel", "throne", "cathedral", "forest", "sword", "wing", "wing-ghost", "lattice", "karborn", "none"];
    public static bool ValidAccent(string? value) => value != null &&
        (Accents.Contains(value) || Regex.IsMatch(value, @"\A#[0-9A-Fa-f]{6}\z"));

    public ProviderKind Protocol { get; init; }
    public string BaseUrl { get; init; } = ProviderPreset.All[0].BaseUrl;
    public string Model { get; init; } = "";
    public string KeyVariable { get; init; } = "";
    public string? Effort { get; init; }
    public int ContextWindow { get; init; } = 64000;
    public int OutputTokens { get; init; } = 4096;
    public int MaxIterations { get; init; } = 25;
    public SubagentRoute? Subagents { get; init; }
    public FallbackPlan? Fallbacks { get; init; }
    public SpeechOptions? Transcription { get; init; }
    public SpeechOptions? Speech { get; init; }
    public ImageOptions? Images { get; init; }
    public CodeOptions? Code { get; init; }
    public DockerTerminalOptions? Docker { get; init; }
    public SshTerminalOptions? Ssh { get; init; }
    public int SubagentLimit { get; init; } = 4;
    public int SubagentIterations { get; init; } = 10;
    public string Instructions { get; init; } = "";
    public bool Vision { get; init; }
    public bool ReadProjectFiles { get; init; } = true;
    public bool AutoReview { get; init; }
    public bool RecallSummaries { get; init; }
    public bool ToolSearch { get; init; }
    public bool CatchUpMissed { get; init; } = true;
    public Toolset DisabledToolsets { get; init; }
    public AccessMode Access { get; init; } = AccessMode.Ask;
    public Appearance Theme { get; init; }
    public string Artwork { get; init; } = "ascend";
    public string Skin { get; init; } = "nous";
    public string Accent { get; init; } = "theme";
    public int ChatTextSize { get; init; } = 15;
    public ChatTypeface ChatFont { get; init; }
    public string? Workspace { get; init; }
    public string? LastSession { get; init; }
    public string? GatewayExecutable { get; init; }
    public string? GatewayProfile { get; init; }
    public bool SendOnEnter { get; init; } = true;
    public bool ShowTrayIcon { get; init; }

    public void Validate()
    {
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var url) ||
            !(url.Scheme == "https" || url.Scheme == "http" && url.IsLoopback) ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
            throw new ArgumentException("Use an HTTPS provider URL or a loopback HTTP address without embedded credentials or query parameters.");
        if (!string.IsNullOrEmpty(KeyVariable) && !Regex.IsMatch(KeyVariable, @"\A[a-zA-Z_][a-zA-Z0-9_]*\z"))
            throw new ArgumentException("Enter the name of an environment variable for the key.");
        if (ContextWindow is < 4096 or > 10000000 || OutputTokens < 1 || OutputTokens >= ContextWindow)
            throw new ArgumentException("The context window must be 4,096 to 10,000,000 tokens and larger than the response limit.");
        if (MaxIterations is < 1 or > 500)
            throw new ArgumentException("Choose between 1 and 500 tool rounds.");
        if (SubagentLimit is < 0 or > 8 || SubagentIterations is < 1 or > 100)
            throw new ArgumentException("Choose 0–8 subagents with 1–100 tool rounds per subagent.");
        if (Subagents != null)
        {
            if (string.IsNullOrWhiteSpace(Subagents.Model)) throw new ArgumentException("Choose a model for subagents.");
            Subagents.Settings().Validate();
        }
        Transcription?.Validate(false);
        Fallbacks?.Validate(this);
        Speech?.Validate(true);
        Images?.Validate();
        Code?.Validate();
        if (Ssh != null && Docker != null) throw new ArgumentException("Choose either SSH or Docker for terminal commands.");
        Docker?.Validate();
        Ssh?.Validate();
        if ((DisabledToolsets & ~Toolset.All) != 0) throw new ArgumentException("Unknown toolset.");
        if (ChatTextSize is < 12 or > 24 || !Enum.IsDefined(ChatFont) || !Skins.Contains(Skin) || !ValidAccent(Accent))
            throw new ArgumentException("Choose a chat size between 12 and 24 and a valid appearance.");
        if (Model is null || Instructions is null || KeyVariable is null || Artwork is null ||
            !Enum.IsDefined(Protocol) || !Enum.IsDefined(Access) || !Enum.IsDefined(Theme))
            throw new ArgumentException("The profile contains an invalid preference.");
    }

    public ProviderOptions Provider(string? temporaryKey = null, string? model = null)
    {
        Validate();
        var key = temporaryKey ?? (KeyVariable.Length == 0 ? null : Environment.GetEnvironmentVariable(KeyVariable));
        if (string.IsNullOrWhiteSpace(key) && KeyVariable.Length != 0)
            throw new InvalidOperationException($"Set {KeyVariable} or enter a temporary provider key in Settings.");
        return new ProviderOptions(Protocol, BaseUrl, model ?? Model, key, OutputTokens, Effort);
    }
}

/// <summary>One private native profile. The original Hermes home is only opened by explicit imports.</summary>
public sealed class Profile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        WriteIndented = true
    };
    public string Root { get; }
    public string Name { get; }
    public string Home { get; }
    public string SessionsPath => Path.Combine(Home, "conversations.db");
    public string RoutinesPath => Path.Combine(Home, "routines.db");
    public string SettingsPath => Path.Combine(Home, "settings.json");
    public string DraftPath => Path.Combine(Home, "draft.md");
    public string IdentityPath => Path.Combine(Home, "SOUL.md");

    public Profile(string? root = null, string name = "default")
    {
        if (!ValidName(name))
            throw new ArgumentException("Use 1–64 letters, digits, hyphens or underscores for the agent name.");
        Root = Path.GetFullPath(root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HermesDotNet"));
        Name = name;
        Home = Path.Combine(Root, "profiles", name);
        if (new DirectoryInfo(Path.Combine(Root, "profiles")).LinkTarget != null)
            throw new IOException("The profiles directory cannot be a symbolic link.");
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(Home);
        else
            Directory.CreateDirectory(Home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (new DirectoryInfo(Home).LinkTarget != null)
            throw new IOException("An agent profile cannot be a symbolic link.");
    }

    public static bool ValidName(string name) =>
        Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z") &&
        !Regex.IsMatch(name, @"^(con|prn|aux|nul|com\d|lpt\d)$", RegexOptions.IgnoreCase);

    public IEnumerable<string> Names() => new DirectoryInfo(Path.Combine(Root, "profiles"))
        .EnumerateDirectories().Where(d => d.LinkTarget == null && ValidName(d.Name))
        .Select(d => d.Name).Order(StringComparer.OrdinalIgnoreCase);

    public Preferences Load()
    {
        if (!File.Exists(SettingsPath)) return new();
        var file = new FileInfo(SettingsPath);
        if (file.LinkTarget != null || file.Length > 1024 * 1024)
            throw new InvalidDataException("Use an ordinary settings.json file no larger than 1 MiB.");
        return ParseSettings(File.ReadAllText(SettingsPath));
    }

    internal static Preferences ParseSettings(string content)
    {
        var settings = JsonSerializer.Deserialize<Preferences>(content, Json)
            ?? throw new InvalidDataException("Agent settings are empty.");
        settings.Validate();
        return settings;
    }

    public void Save(Preferences settings)
    {
        using var lease = LockSettings();
        SaveCore(settings);
    }

    // Both clients share a settings file. A navigation update must never rewrite an
    // endpoint, credential variable or permissions changed by another running client.
    internal Preferences Save(Preferences settings, Preferences expected)
    {
        using var lease = LockSettings();
        var current = Load();
        if (current with { LastSession = expected.LastSession } != expected)
            throw new InvalidOperationException("Another process changed this profile. Reopen it before saving settings.");
        if (settings.LastSession == expected.LastSession) settings = settings with { LastSession = current.LastSession };
        SaveCore(settings);
        return settings;
    }

    internal void Remember(string? sessionId, Action<string?> visiting)
    {
        using var lease = LockSettings();
        var current = Load();
        visiting(current.LastSession);
        if (current.LastSession != sessionId) SaveCore(current with { LastSession = sessionId });
    }

    internal FileStream LockSettings() => LockSettings(null);

    internal FileStream LockSettings(Func<string, FileStream>? acquire)
    {
        var path = Path.Combine(Home, "settings.lock");
        for (int attempt = 0; ; attempt++)
        {
            try { return acquire != null ? acquire(path) : new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
            catch (IOException) when (attempt < 20) { Thread.Sleep(10); }
        }
    }

    private void SaveCore(Preferences settings)
    {
        settings.Validate();
        var value = JsonSerializer.Serialize(settings, Json);
        if (System.Text.Encoding.UTF8.GetByteCount(value) > 1024 * 1024) throw new InvalidDataException("Agent settings exceed 1 MiB.");
        WriteAtomic(SettingsPath, value);
    }

    public string? ReadIdentity()
    {
        var info = new FileInfo(IdentityPath);
        if (info.LinkTarget != null || info.Exists && info.Length > 1024 * 1024)
            throw new IOException("Use an ordinary SOUL.md file up to 1 MiB.");
        return info.Exists ? File.ReadAllText(info.FullName, new System.Text.UTF8Encoding(false, true)) : null;
    }

    public void SaveIdentity(string? text, string? expected)
    {
        using var lease = LockSettings();
        if (ReadIdentity() != expected) throw new IOException("The identity changed elsewhere. Reopen it before saving.");
        if (string.IsNullOrWhiteSpace(text)) File.Delete(IdentityPath);
        else
        {
            if (System.Text.Encoding.UTF8.GetByteCount(text) > 1024 * 1024)
                throw new InvalidDataException("Agent identity exceeds 1 MiB.");
            WriteAtomic(IdentityPath, text);
        }
    }

    public string ReadDraft()
    {
        var info = new FileInfo(DraftPath);
        if (info.LinkTarget != null || info.Exists && info.Length > 4 * 1024 * 1024)
            throw new IOException("Use an ordinary draft.md file up to 4 MiB.");
        return info.Exists ? File.ReadAllText(info.FullName) : "";
    }

    public void SaveConnection(string file, string json, string? expected)
    {
        int maximum = file switch
        {
            "mcp.json" or "pricing.json" => 256 * 1024,
            "web.json" or "a2a.json" => 64 * 1024,
            _ => throw new ArgumentException("Choose a supported connection file.")
        };
        if (System.Text.Encoding.UTF8.GetByteCount(json) > maximum) throw new InvalidDataException("Connection settings are too large.");
        using var lease = LockSettings();
        var path = Path.Combine(Home, file);
        var current = new FileInfo(path);
        if (current.LinkTarget != null || current.Exists && current.Length > maximum ||
            (current.Exists ? File.ReadAllText(path) : null) != expected)
            throw new IOException("The connection file changed. Reopen this editor to load the latest version.");
        WriteAtomic(path, json);
    }

    public static void WriteAtomic(string path, string content)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                using var writer = new StreamWriter(file);
                writer.Write(content);
                writer.Flush();
                file.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
