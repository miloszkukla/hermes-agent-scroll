using System.Security.Cryptography;
using System.Text;
using Hermes.Context;

namespace Hermes.A2A;

internal sealed class InboundSettings
{
    sealed record Caller(string Name, string TokenVariable);
    sealed record Configuration(string Name, Caller[] Callers, int MaxTurns = 5, int RateLimit = 60,
        int TimeoutSeconds = 120);
    readonly Dictionary<string, byte[]> _credentials = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Queue<DateTimeOffset>> _requests = new();
    readonly List<string> _redactions = [];

    internal string Name { get; }
    internal int MaxTurns { get; }
    internal int RateLimit { get; }
    internal int TimeoutSeconds { get; }

    internal InboundSettings(string path, string? workspace, string apiKey, Func<string, string?>? read = null)
    {
        read ??= Environment.GetEnvironmentVariable;
        if (workspace != null) Settings.CheckDirectory(new DirectoryInfo(Path.GetFullPath(workspace)));
        var config = Settings.Parse<Configuration>(Settings.Read(path, workspace));
        if (config.Name.Length is < 1 or > 80 || config.Name.Any(char.IsControl) || config.Callers.Length is < 1 or > 32 ||
            config.MaxTurns is < 1 or > 20 || config.RateLimit is < 1 or > 300 || config.TimeoutSeconds is < 1 or > 300)
            throw new ArgumentException("Invalid A2A agent name, callers or limits.");
        MaxTurns = config.MaxTurns;
        RateLimit = config.RateLimit;
        TimeoutSeconds = config.TimeoutSeconds;
        _redactions.Add(apiKey);
        foreach (var caller in config.Callers)
        {
            if (caller == null || !Settings.Name(caller.Name) || !Settings.Variable(caller.TokenVariable))
                throw new ArgumentException("Choose a dedicated A2A environment variable and a short caller name.");
            var token = read(caller.TokenVariable);
            if (token is not { Length: >= 24 } || !Settings.Credential(token) || _redactions.Contains(token) ||
                !_credentials.TryAdd(caller.Name, Hash(token)))
                throw new ArgumentException("A2A callers need distinct names and dedicated bearer tokens of at least 24 characters.");
            _requests[caller.Name] = [];
            _redactions.Add(token);
        }
        Name = Clean(config.Name);
        if (Name != config.Name) throw new ArgumentException("Do not put credentials in the A2A name.");
    }

    static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
    internal string Clean(string text) => SecretRedactor.Redact(text, _redactions);

    internal string? Authenticate(string? authorization)
    {
        if (authorization == null || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            !Settings.Credential(authorization[7..])) return null;
        var presented = Hash(authorization[7..]);
        string? identity = null;
        foreach (var (name, hash) in _credentials)
            if (CryptographicOperations.FixedTimeEquals(hash, presented)) identity = name;
        return identity;
    }

    internal bool Admit(string owner, DateTimeOffset now)
    {
        var queue = _requests[owner];
        lock (queue)
        {
            while (queue.TryPeek(out var first) && first <= now.AddMinutes(-1)) queue.Dequeue();
            if (queue.Count >= RateLimit) return false;
            queue.Enqueue(now);
            return true;
        }
    }
}
