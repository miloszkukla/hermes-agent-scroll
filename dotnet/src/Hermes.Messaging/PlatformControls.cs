using Hermes.Speech;

namespace Hermes.Messaging;

public sealed record PlatformCommand(string? Name, bool? Pause);

/// <summary>One reviewed retry cycle. No transport details or account identities are exposed.</summary>
public sealed class PlatformStatus
{
    internal PlatformStatus(string owner, string name, string state, int attempts, long revision) =>
        (Owner, Name, State, Attempts, Revision) = (owner, name, state, attempts, revision);

    internal string Owner { get; }
    internal long Revision { get; }
    public string Name { get; }
    public string State { get; }
    public int Attempts { get; }
    public bool CanPause => State == "retrying";
    public bool CanResume => State == "paused";
    public string Description => State switch
    {
        "retrying" when Attempts == 0 => Name + " · retry requested",
        "retrying" => $"{Name} · retrying · {Attempts} failed attempt{(Attempts == 1 ? "" : "s")}",
        "failed" => Name + " · failed · check configuration and restart messaging",
        "paused" => Name + " · reconnection paused",
        _ => Name + " · " + State
    };
}

public sealed class PlatformSnapshot
{
    internal PlatformSnapshot(bool running, IEnumerable<PlatformStatus> rows, bool unavailable = false)
    {
        Running = running;
        Platforms = Array.AsReadOnly(rows.ToArray());
        var header = running ? "Messaging host running." : unavailable
            ? "Messaging status unavailable. Refresh before making changes."
            : "No running messaging host detected.";
        Summary = Platforms.Count == 0 ? header : header + "\n" + string.Join('\n', Platforms.Select(s => s.Description));
    }

    public bool Running { get; }
    public IReadOnlyList<PlatformStatus> Platforms { get; }
    public string Summary { get; }
}

/// <summary>Local operator controls for one profile's running messaging host.</summary>
public sealed class PlatformControls
{
    internal static readonly string[] Names = ["telegram", "discord", "slack", "matrix", "mattermost", "signal", "whatsapp", "email"];
    internal const string Usage = "Use /platforms list, /platforms pause NAME or /platforms resume NAME.";
    internal const string Changed = "The reconnect state changed or could not be confirmed. Refresh /platforms before trying again.";
    private readonly string _database;
    private readonly Func<IReadOnlyList<string>> _configured;

    public PlatformControls(string databasePath, SpeechOptions? transcription = null)
        : this(databasePath, () => MessagingHost.ConfiguredPlatforms(transcription)) { }

    internal PlatformControls(string databasePath, Func<IReadOnlyList<string>> configured) =>
        (_database, _configured) = (Path.GetFullPath(databasePath), configured);

    internal static bool Reserved(string text)
    {
        Span<char> name = stackalloc char[8];
        ReadOnlySpan<char> command = name[..TransferControl.Prefix(text, name)];
        return command.StartsWith("platform", StringComparison.OrdinalIgnoreCase) ||
            command.StartsWith("gateway", StringComparison.OrdinalIgnoreCase);
    }

    public static PlatformCommand Parse(string argument)
    {
        if (argument.Length > 128 || argument.Any(char.IsControl)) throw new ArgumentException(Usage);
        var parts = argument.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts is [] or ["list"]) return new(null, null);
        if (parts is ["pause" or "resume", var name] && Names.Contains(name, StringComparer.Ordinal))
            return new(name, parts[0] == "pause");
        throw new ArgumentException(Usage);
    }

    public PlatformSnapshot Read(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (PlatformLink.Read(_database, null, false, token) is { } active) return active;
            var configured = _configured();
            return new(false, Names.Where(name => configured.Contains(name, StringComparer.Ordinal))
                .Select(name => new PlatformStatus("", name, "configured", 0, 0)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            token.ThrowIfCancellationRequested();
            return new(false, [], unavailable: true);
        }
    }

    public PlatformSnapshot Apply(PlatformStatus reviewed, bool pause, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        token.ThrowIfCancellationRequested();
        if (!(pause ? reviewed.CanPause : reviewed.CanResume))
            throw new InvalidOperationException(pause
                ? "Only a platform waiting to reconnect can be paused."
                : "Only a paused platform can be resumed.");
        try
        {
            return PlatformLink.Read(_database, reviewed, pause, token) ?? throw new InvalidOperationException();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException(Changed);
        }
    }
}
