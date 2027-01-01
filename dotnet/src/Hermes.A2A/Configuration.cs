using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Context;

namespace Hermes.A2A;

public sealed record A2aPeer(string Name, string Url)
{
    public string? RpcUrl { get; init; }
    public string? Tenant { get; init; }
    public string? TokenVariable { get; init; }
    public string[] Capabilities { get; init; } = [];
    public int TimeoutSeconds { get; init; } = 120;
}

public sealed partial class A2aTools
{
    sealed record Configuration(A2aPeer[] Peers);

    /// <summary>Validate the operator's outbound settings without reading secrets or making network requests.</summary>
    public static IReadOnlyList<A2aPeer> Validate(string json)
    {
        var config = Settings.Parse<Configuration>(json);
        if (config.Peers.Length > 32)
            throw new ArgumentException("Configure at most 32 A2A peers.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var credentials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var peer in config.Peers)
        {
            if (peer == null || !Settings.Name(peer.Name) || !names.Add(peer.Name))
                throw new ArgumentException("Use unique A2A names with letters, digits, hyphens or underscores.");
            var origin = Address(peer.Url);
            if (peer.RpcUrl != null && Address(peer.RpcUrl).GetLeftPart(UriPartial.Authority) != origin.GetLeftPart(UriPartial.Authority))
                throw new ArgumentException("The A2A RPC address must use the peer's exact origin.");
            if (peer.Tenant != null && !Settings.Name(peer.Tenant) ||
                peer.TokenVariable != null && (!Settings.Variable(peer.TokenVariable) || !credentials.Add(peer.TokenVariable)) ||
                peer.TimeoutSeconds is < 1 or > 300 || peer.Capabilities.Length > 64 ||
                peer.Capabilities.Any(c => !Settings.Name(c)))
                throw new ArgumentException("Invalid A2A tenant, token variable, capability or timeout.");
        }
        return config.Peers;
    }

    static Uri Address(string value)
    {
        if (value.Length > 2048 || value.Any(c => c is < '!' or > '~') || !Uri.TryCreate(value, UriKind.Absolute, out var address) ||
            !address.IsWellFormedOriginalString() || address.Port < 1 || address.Scheme is not ("http" or "https") ||
            address.Scheme == "http" && !(address.Host == "localhost" ||
                IPAddress.TryParse(address.Host, out var host) && IPAddress.IsLoopback(host)) ||
            address.UserInfo.Length > 0 || address.Query.Length > 0 || address.Fragment.Length > 0 ||
            value.IndexOfAny(['%', '@', '\\']) >= 0 || value.Split('/').Any(s => s is "." or "..") ||
            SecretRedactor.Redact(value) != value)
            throw new ArgumentException("Use an HTTPS A2A endpoint or loopback HTTP address without credentials, queries or fragments.");
        return address;
    }
}

internal static class Settings
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 24
    };

    internal static bool Name(string? name) => name is { Length: > 0 and <= 64 } &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static bool Variable(string name) =>
        name.Length is > 0 and <= 128 && (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') &&
        !name.Equals("API_SERVER_KEY", StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("HERMES_REMOTE_", StringComparison.OrdinalIgnoreCase);

    internal static bool Credential(string? value) =>
        value is { Length: > 0 and <= 4096 } && value.All(c => c is >= '!' and <= '~' and not ',');

    internal static T Parse<T>(string text) where T : class
    {
        if (Encoding.UTF8.GetByteCount(text) > 65536) throw new ArgumentException("A2A settings must fit in 64 KiB.");
        try { return JsonSerializer.Deserialize<T>(text, Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new ArgumentException("Invalid A2A settings. Check for missing, unknown or duplicate fields."); }
    }

    internal static string Read(string path, string? workspace = null)
    {
        var file = new FileInfo(Path.GetFullPath(path));
        if (workspace != null)
        {
            var root = Path.GetFullPath(workspace);
            var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            if (file.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Keep the A2A settings outside the workspace.");
        }
        if (file.LinkTarget != null) throw new ArgumentException("Choose an unlinked A2A settings file.");
        CheckDirectory(file.Directory);
        using var input = file.OpenRead();
        if (input.Length is < 1 or > 65536) throw new ArgumentException("A2A settings must fit in 64 KiB.");
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new ArgumentException("A2A settings changed while being read.");
        return Encoding.UTF8.GetString(bytes).TrimStart('\ufeff');
    }

    internal static void CheckDirectory(DirectoryInfo? directory)
    {
        for (var item = directory; item != null; item = item.Parent)
            if (item.LinkTarget != null) throw new ArgumentException("Keep A2A data outside symbolic links.");
    }
}
