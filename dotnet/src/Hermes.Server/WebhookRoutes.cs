using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Hermes.Server;

/// <summary>Operator-owned configuration, read exactly once before opening the listener.</summary>
internal sealed partial class WebhookRoutes
{
    private sealed record Configuration(Dictionary<string, Definition> Routes);
    private sealed record Definition(string Signature, string SecretEnv, string Prompt = "", string[]? Events = null,
        int RateLimit = 30, int MaxBodyBytes = 1_048_576, int TimeoutSeconds = 60);

    private sealed class Route(Definition definition, WebhookSignature signature)
    {
        private readonly Queue<long> _attempts = [];
        internal Definition Options => definition;
        internal WebhookSignature Signature => signature;

        internal bool AdmitAttempt(long now)
        {
            lock (_attempts)
            {
                while (_attempts.TryPeek(out var oldest) && oldest <= now - 60)
                    _attempts.Dequeue();
                if (_attempts.Count >= definition.RateLimit) return false;
                _attempts.Enqueue(now);
                return true;
            }
        }
    }

    private readonly Dictionary<string, Route> _routes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _fingerprints = new(StringComparer.Ordinal);

    internal bool UsesCredential(string value) => _fingerprints.Contains(ApiInput.Hash(value));

    internal static WebhookRoutes Load(string path, string? workspace, byte[] apiHash,
        Func<string, string?>? readSecret = null)
    {
        readSecret ??= Environment.GetEnvironmentVariable;
        var file = new FileInfo(Path.GetFullPath(path));
        if (file.LinkTarget != null || HasLinkedParent(file.Directory))
            throw new ArgumentException("Choose a webhook configuration outside symbolic links.");
        if (workspace != null)
        {
            var root = new DirectoryInfo(Path.GetFullPath(workspace));
            var prefix = Path.EndsInDirectorySeparator(root.FullName) ? root.FullName : root.FullName + Path.DirectorySeparatorChar;
            if (HasLinkedParent(root) || file.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Keep the webhook configuration outside the approved workspace and linked folders.");
        }

        Configuration config;
        try
        {
            using var input = file.OpenRead();
            if (input.Length is < 1 or > 65_536) throw new ArgumentException("Webhook configuration must fit in 64 KiB.");
            var content = new byte[input.Length];
            input.ReadExactly(content);
            if (input.ReadByte() != -1) throw new ArgumentException("Webhook configuration changed while loading.");
            config = JsonSerializer.Deserialize<Configuration>(content, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                AllowDuplicateProperties = false,
                RespectNullableAnnotations = true,
                RespectRequiredConstructorParameters = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                MaxDepth = 8
            }) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new ArgumentException("Invalid webhook configuration. Use the supported route fields and unique names.");
        }
        if (config.Routes.Count is < 1 or > 64)
            throw new ArgumentException("Configure between one and 64 webhook routes.");

        return Build(config.Routes, apiHash, readSecret);
    }

    internal static WebhookRoutes? Prepare(IReadOnlyList<WebhookRoute> settings, byte[] apiHash,
        Func<string, string?> readSecret, List<string> reserved)
    {
        var routes = settings.Where(route => route.Enabled).ToDictionary(route => route.Name, DefinitionOf, StringComparer.Ordinal);
        return routes.Count == 0 ? null : Build(routes, apiHash, readSecret, reserved);
    }

    private static Definition DefinitionOf(WebhookRoute route) => new(route.Signature, route.SecretEnv, route.Prompt,
        route.Events, route.RateLimit, route.MaxBodyBytes, route.TimeoutSeconds);

    internal static void Validate(WebhookRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        Validate(route.Name, DefinitionOf(route));
    }

    internal static bool ValidVariable(string? name) => name != null && VariableName().IsMatch(name);

    private static void Validate(string name, Definition? definition)
    {
        if (name == null || !RouteName().IsMatch(name) || definition == null)
            throw new ArgumentException("Use a short alphanumeric webhook route name with optional underscores and hyphens.");
        if (!ValidVariable(definition.SecretEnv) ||
            definition.SecretEnv.Equals("API_SERVER_KEY", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a dedicated environment variable for each webhook secret.");
        WebhookSignature.ValidateScheme(definition.Signature);
        if (definition.RateLimit is < 1 or > 300 || definition.MaxBodyBytes is < 1 or > 1_048_576 ||
            definition.TimeoutSeconds is < 1 or > 300 || definition.Prompt == null || definition.Prompt.Length > 4096 ||
            definition.Prompt.Contains('\0') || definition.Events is { Length: > 128 } ||
            definition.Events?.Any(e => !ValidEvent(e)) == true)
            throw new ArgumentException("Invalid webhook limits, event names or prompt.");
    }

    private static WebhookRoutes Build(Dictionary<string, Definition> definitions, byte[] apiHash,
        Func<string, string?> readSecret, List<string>? reserved = null)
    {
        var routes = new WebhookRoutes();
        var keys = routes._fingerprints;
        keys.Add(Convert.ToHexString(apiHash));
        foreach (var (name, definition) in definitions)
        {
            Validate(name, definition);
            var secret = readSecret(definition.SecretEnv);
            if (string.IsNullOrWhiteSpace(secret))
                throw new ArgumentException($"Set the environment variable {definition.SecretEnv} for webhook route {name}.");
            var signature = new WebhookSignature(definition.Signature, secret, reserved);
            var raw = ApiInput.Hash(secret);
            if (keys.Contains(raw) || !keys.Add(signature.KeyFingerprint))
                throw new ArgumentException("Use separate signing secrets for webhook routes and the API bearer.");
            keys.Add(raw);
            reserved?.Add(secret);
            routes._routes.Add(name, new Route(definition, signature));
        }
        return routes;
    }

    private static bool ValidEvent(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && !value.Any(char.IsControl);

    private static bool HasLinkedParent(DirectoryInfo? directory)
    {
        for (; directory != null; directory = directory.Parent)
            if (directory.LinkTarget != null) return true;
        return false;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z")]
    private static partial Regex RouteName();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z")]
    private static partial Regex VariableName();
}
