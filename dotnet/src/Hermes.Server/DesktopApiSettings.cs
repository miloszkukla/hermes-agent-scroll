using System.Text.Json.Serialization;
using Hermes.Context;
using Hermes.Tools;
using Microsoft.Data.Sqlite;

namespace Hermes.Server;

/// <summary>Operator-owned route. Only the name of its signing-key variable is persisted.</summary>
public sealed record WebhookRoute(string Name, string Signature, string SecretEnv, string Prompt = "",
    string[]? Events = null, int RateLimit = 30, int MaxBodyBytes = 1_048_576, int TimeoutSeconds = 60,
    bool Enabled = false);

public sealed record DesktopApiSettings(int Port, string KeyEnv, IReadOnlyList<WebhookRoute> Routes)
{
    public static DesktopApiSettings Default => new(8642, "API_SERVER_KEY", []);
}

public sealed record WebhookPreview(string EventType, bool Accepted, string Prompt);

/// <summary>Profile-local editor storage. The listener holds the same lease used by settings writers.</summary>
internal sealed class DesktopApiStore(string home)
{
    private const int MaxBytes = 65_536;
    private const string FileName = "desktop-api.json";
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
        WriteIndented = true
    };
    private readonly FileAccessPolicy _files = new(home);
    private DesktopApiSettings? _current;
    private byte[]? _saved;

    internal DesktopApiSettings Settings => Copy(_current ?? Reload());

    internal static DesktopApiSettings Copy(DesktopApiSettings value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Port is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(value), "Choose a port from 0 to 65535.");
        if (!WebhookRoutes.ValidVariable(value.KeyEnv))
            throw new ArgumentException("Choose the name of an environment variable for the API bearer.");
        if (value.Routes == null || value.Routes.Count > 64)
            throw new ArgumentException("Configure at most 64 webhook routes.");

        var names = new HashSet<string>(StringComparer.Ordinal);
        var variables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { value.KeyEnv };
        var routes = new List<WebhookRoute>();
        foreach (var route in value.Routes)
        {
            WebhookRoutes.Validate(route);
            if (!names.Add(route.Name))
                throw new ArgumentException("Use a unique name for each route.");
            if (!variables.Add(route.SecretEnv))
                throw new ArgumentException("Use separate environment variables for the API and every route.");
            routes.Add(route with { Events = route.Events?.ToArray() });
        }
        return value with { Routes = routes.AsReadOnly() };
    }

    internal static byte[] Encode(DesktopApiSettings value)
    {
        // Pasted API keys or credential assignments have no place in a template or event label.
        static bool Sensitive(string field) => SecretRedactor.Redact(field) != field;
        if (Sensitive(value.KeyEnv) || value.Routes.Any(route => Sensitive(route.Name) || Sensitive(route.SecretEnv) ||
            Sensitive(route.Prompt) || route.Events?.Any(Sensitive) == true))
            throw new ArgumentException("Remove credential-like text. Enter environment variable names only.");
        byte[] content = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (content.Length > MaxBytes)
            throw new ArgumentException("The desktop API settings must fit in 64 KiB.");
        return content;
    }

    private byte[]? Read()
    {
        FileAccessPolicy.RejectLinkedAncestors(_files.Root);
        string path = _files.Resolve(FileName);
        if (Directory.Exists(path))
            throw new InvalidDataException("Use a regular file for desktop API settings.");
        return File.Exists(path) ? _files.ReadBytes(path, MaxBytes) : null;
    }

    internal DesktopApiSettings Reload()
    {
        byte[]? content = Read();
        DesktopApiSettings parsed;
        try
        {
            parsed = content == null ? DesktopApiSettings.Default :
                JsonSerializer.Deserialize<DesktopApiSettings>(content, Json) ?? throw new JsonException();
            parsed = Copy(parsed);
            _ = Encode(parsed);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException("Invalid desktop-api.json in this profile. Correct or move the file before reopening the editor.");
        }
        _current = parsed;
        _saved = content;
        return Copy(parsed);
    }

    internal void EnsureCurrent()
    {
        if (_current == null)
        {
            Reload();
            return;
        }
        byte[]? actual = Read();
        if ((actual == null) != (_saved == null) || !actual.AsSpan().SequenceEqual(_saved))
            throw new InvalidOperationException("The desktop API settings changed elsewhere. Reload them before continuing.");
    }

    internal void Save(DesktopApiSettings value, byte[] content)
    {
        using var lease = Lease();
        EnsureCurrent();
        _files.WriteAtomic(FileName, content, replace: _saved != null, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _saved = content;
        _current = value;
    }

    internal FileStream Lease()
    {
        FileAccessPolicy.RejectLinkedAncestors(_files.Root);
        string path = _files.Resolve("desktop-api.lock");
        if (File.Exists(path) && !FileAccessPolicy.IsRegular(path))
            throw new InvalidDataException("Use an ordinary desktop API lock file.");
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try { return new FileStream(path, options); }
        catch (IOException)
        {
            throw new IOException("The local API is in use or the profile cannot be locked.");
        }
    }

    internal int CountApiJobs()
    {
        // Inspect only. Creating a scheduler here would recover abandoned runs before the user chose Start.
        FileAccessPolicy.RejectLinkedAncestors(_files.Root);
        string path = _files.Resolve("api-routines.db");
        if (!File.Exists(path))
            return 0;
        foreach (var name in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
        {
            if (File.Exists(_files.Resolve(name)) && !FileAccessPolicy.IsRegular(name))
                throw new InvalidDataException("Use a regular API job database and journals.");
        }
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA trusted_schema = OFF;
            SELECT count(*) FROM routines j
            WHERE (next_at IS NOT NULL AND json_extract(draft, '$.Paused') = 0)
                OR EXISTS (SELECT 1 FROM routine_runs r WHERE r.routine_id = j.id AND r.status = 'Running');
            """;
        return Convert.ToInt32(command.ExecuteScalar());
    }
}
