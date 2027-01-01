using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Hermes.Context;
using Hermes.Core;
using ModelContextProtocol.Client;

namespace Hermes.Mcp;

internal sealed record McpConfiguration
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        MaxDepth = 16
    };

    public bool Enabled { get; init; }
    public Dictionary<string, ServerConfig> McpServers { get; init; } = [];

    public static async Task<McpConfiguration> LoadAsync(string profileHome, CancellationToken token)
    {
        var file = new FileInfo(Path.Combine(profileHome, "mcp.json"));
        if (!file.Exists)
            return new();
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length is <= 0 or > 262_144)
            throw new InvalidDataException("MCP configuration must be a regular file up to 256 KiB.");
        var json = await File.ReadAllTextAsync(file.FullName, token).ConfigureAwait(false);
        return Parse(json);
    }

    public static McpConfiguration Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > 262_144)
            throw new InvalidDataException("Enter MCP configuration JSON up to 256 KiB.");
        var config = JsonSerializer.Deserialize<McpConfiguration>(json, Options);
        if (config == null || config.McpServers.Count > 32 || config.McpServers.Any(pair => pair.Value == null))
            throw new InvalidDataException("Invalid MCP configuration.");
        return config;
    }
}

internal sealed record ToolFilter
{
    public JsonElement Include { get; init; }
    public JsonElement Exclude { get; init; }
    public JsonElement Selected { get; init; }
    public bool Resources { get; init; }
    public bool Prompts { get; init; }

    private static IEnumerable<string>? Patterns(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Undefined => null,
        JsonValueKind.String => [element.GetString()!],
        JsonValueKind.Array => element.EnumerateArray().Select(p => p.ValueKind == JsonValueKind.String
            ? p.GetString()! : throw new InvalidDataException("MCP tool filters accept only strings.")).ToArray(),
        _ => throw new InvalidDataException("MCP tool filters must be a string or an array of strings.")
    };

    internal Func<string, bool> Compile(bool ignoreSelection = false)
    {
        var include = Patterns(Include);
        var exclude = Patterns(Exclude);
        var selected = McpPickerPolicy.Mask(this);
        static bool Matches(IEnumerable<string> patterns, string name) =>
            patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, name, ignoreCase: false));
        return name => (ignoreSelection || selected == null || selected.Contains(name)) &&
            (include == null || Matches(include, name)) && (exclude == null || !Matches(exclude, name));
    }
}

internal sealed record ServerConfig
{
    public bool Enabled { get; init; } = true;
    public string? Command { get; init; }
    public string[] Args { get; init; } = [];
    public string? Cwd { get; init; }
    public Dictionary<string, string> Env { get; init; } = [];
    public string? Url { get; init; }
    public Dictionary<string, string> Headers { get; init; } = [];
    public ToolFilter Tools { get; init; } = new();
    public int ConnectTimeout { get; init; } = 20;
    public int Timeout { get; init; } = 120;

    private static readonly Regex EnvReference = new(@"\$\{(?:env:)?([a-zA-Z_][a-zA-Z0-9_]*)\}", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public ApprovalRequest StartupRequest(string name)
    {
        if (ConnectTimeout is < 1 or > 120 || Timeout is < 1 or > 3600 || (Command == null) == (Url == null))
            throw new InvalidDataException("Invalid MCP server configuration.");

        if (Command != null)
        {
            if (string.IsNullOrWhiteSpace(Command) || Command.Any(char.IsControl) ||
                (!Path.IsPathFullyQualified(Command) && Command.IndexOfAny(['/', '\\', ':']) >= 0) ||
                Cwd != null && (!Path.IsPathFullyQualified(Cwd) || Cwd.Any(char.IsControl)) ||
                Headers.Count != 0 || Args.Any(a => a == null || a.Contains('\0')) ||
                Env.Any(pair => !Regex.IsMatch(pair.Key, @"\A[A-Za-z_][A-Za-z0-9_]*\z") || pair.Value == null ||
                    pair.Value.Contains('\0')))
                throw new InvalidDataException("Invalid MCP command, arguments, working directory or environment.");
            var launch = string.Join(' ', Args.Prepend(Command));
            if (SecretRedactor.Redact(launch) != launch || EnvReference.IsMatch(launch))
                throw new InvalidDataException("Use environment variables for MCP credentials.");
            var details = JsonSerializer.Serialize(new
            {
                command = Command,
                args = Args,
                cwd = Cwd ?? AppContext.BaseDirectory,
                environment = Env.Keys,
                resources = Tools.Resources,
                prompts = Tools.Prompts,
                variables = VariableNames(Env)
            }, Indented);
            return new("mcp_connect", $"Start {name} and list its MCP tools", details +
                "\n\nThis executable runs with your account's permissions. Each tool call needs separate approval.");
        }

        if (Url == null || Url.Any(char.IsControl) || Url.Contains('\\') || !Uri.TryCreate(Url, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            Args.Length != 0 || Cwd != null || Env.Count != 0 || Headers.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Headers.Count ||
            Headers.Any(h => h.Value == null || !Regex.IsMatch(h.Key, @"\A[A-Za-z0-9-]+\z") ||
                h.Key.ToLowerInvariant() is "host" or "content-length" or "connection" or "transfer-encoding"
                    or "mcp-session-id" or "mcp-protocol-version" or "cookie" or "proxy-authorization" ||
                h.Value.Any(char.IsControl)))
            throw new InvalidDataException("Invalid MCP URL or headers.");

        var destination = JsonSerializer.Serialize(new
        {
            endpoint = uri.AbsoluteUri,
            headers = Headers.Keys,
            resources = Tools.Resources,
            prompts = Tools.Prompts,
            variables = VariableNames(Headers)
        }, Indented);
        return new("mcp_connect", $"Connect to {name} and list its MCP tools", destination);
    }

    private static string[] VariableNames(Dictionary<string, string> values)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values.Values)
        {
            var remainder = EnvReference.Replace(value, match =>
            {
                names.Add(match.Groups[1].Value);
                return "";
            });
            if (remainder.Contains("${", StringComparison.Ordinal))
                throw new InvalidDataException("Use a valid environment variable name in MCP settings.");
        }
        return names.ToArray();
    }

    public IClientTransport CreateTransport(string name, HashSet<string> secrets, out HttpClient? http,
        bool privateValues = false)
    {
        int remaining = 1_048_576;
        string Resolve(string raw)
        {
            var value = EnvReference.Replace(raw, match =>
            {
                var key = match.Groups[1].Value;
                var resolved = Environment.GetEnvironmentVariable(key);
                if (string.IsNullOrEmpty(resolved))
                    throw new MissingVariableException(key);
                if (privateValues && (remaining -= Encoding.UTF8.GetByteCount(resolved)) < 0)
                    throw new InvalidDataException("MCP environment values exceed the inspection limit.");
                secrets.Add(resolved);
                return resolved;
            });
            if (value.Contains('\0'))
                throw new InvalidDataException("Invalid MCP value.");
            return value;
        }

        http = null;
        if (Command != null)
        {
            if (Cwd != null && !Directory.Exists(Cwd))
                throw new DirectoryNotFoundException();
            var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
            foreach (var (key, raw) in Env)
            {
                var value = Resolve(raw);
                environment[key] = value;
                if (privateValues || SecretRedactor.Redact(key + "=" + value) != key + "=" + value)
                    secrets.Add(value);
            }

            return new StdioClientTransport(new()
            {
                Name = name,
                Command = Command,
                Arguments = Args,
                WorkingDirectory = Cwd ?? AppContext.BaseDirectory,
                InheritEnvironmentVariables = false,
                EnvironmentVariables = environment,
                ShutdownTimeout = TimeSpan.FromSeconds(2)
            });
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, raw) in Headers)
        {
            var value = Resolve(raw);
            if (value.Any(char.IsControl) || !headers.TryAdd(key, value))
                throw new InvalidDataException("Invalid MCP header.");
            secrets.Add(value);
            if (value.Contains(' '))
                secrets.Add(value[(value.IndexOf(' ') + 1)..]);
        }

        // Credentials must not follow redirects, and cookies must not cross profile boundaries.
        http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(Timeout)
        };
        return new HttpClientTransport(new()
        {
            Name = name,
            Endpoint = new Uri(Url!),
            TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false,
            AdditionalHeaders = headers,
            MaxReconnectionAttempts = 0
        }, http, ownsHttpClient: false);
    }
}

internal sealed class MissingVariableException(string name) : Exception
{
    public string VariableName => name;
}
