using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Context;
using Hermes.Gateway;

namespace Hermes.Application;

/// <summary>Connection details only. Starting a service and submitting a credential are separate operator actions.</summary>
public sealed record GatewayBookmark(string Name, string Address, RemoteGatewayAuthentication? Authentication = null,
    string? RemoteHermes = null, string? GatewayProfile = null, int? Port = null)
{
    [JsonIgnore] public bool IsSsh => RemoteHermes != null;

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 64 || Name.Trim() != Name ||
            string.IsNullOrWhiteSpace(Address) || Address.Length > 2048)
            throw new ArgumentException("Enter a name of at most 64 characters and a gateway address.");
        foreach (var value in new[] { Name, Address, RemoteHermes, GatewayProfile })
            if (value != null && (value.Length > 2048 || value.Any(char.IsControl) || SecretRedactor.Redact(value) != value))
                throw new ArgumentException("Keep credentials and control characters out of saved addresses.");
        if (IsSsh)
        {
            if (Authentication != null) throw new ArgumentException("An SSH connection uses your OpenSSH configuration.");
            GatewayClient.ValidateSshAddress(Address, GatewayProfile, Port, RemoteHermes!);
        }
        else
        {
            if (Authentication == null || !Enum.IsDefined(Authentication.Value) || Port != null || GatewayProfile != null ||
                !Uri.TryCreate(Address, UriKind.Absolute, out var url))
                throw new ArgumentException("Use a remote gateway URL and authentication type.");
            GatewayClient.ValidateRemoteAddress(url);
        }
    }

    public override string ToString() => $"{Name}   ·   {(IsSsh ? "SSH" : "Server")}";
}

public sealed class GatewayBookmarks(Profile profile)
{
    private const int MaxBytes = 128 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        MaxDepth = 5,
        WriteIndented = true
    };
    public string FilePath { get; } = Path.Combine(profile.Home, "gateway-addresses.json");

    public IReadOnlyList<GatewayBookmark> List()
    {
        var file = new FileInfo(FilePath);
        if (file.LinkTarget != null || file.Exists && file.Length > MaxBytes)
            throw new InvalidDataException("Open an ordinary gateway-addresses.json file up to 128 KiB.");
        if (!file.Exists) return [];
        try
        {
            var rows = JsonSerializer.Deserialize<GatewayBookmark[]>(File.ReadAllBytes(FilePath), Json);
            if (rows == null || rows.Length > 32 || rows.Any(row => row == null) ||
                rows.Select(row => row.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != rows.Length)
                throw new InvalidDataException("Use up to 32 uniquely named gateway addresses.");
            foreach (var row in rows) row.Validate();
            return rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException("Check the saved names and addresses in gateway-addresses.json.");
        }
    }

    public void Add(GatewayBookmark value)
    {
        value.Validate();
        using var lease = Lock();
        var rows = List();
        if (rows.Any(r => string.Equals(r.Name, value.Name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("This name is already in use. Choose a different name.");
        if (rows.Count >= 32) throw new InvalidOperationException("Remove a saved address before adding another.");
        Write([.. rows, value]);
    }

    public void Remove(GatewayBookmark expected)
    {
        using var lease = Lock();
        var rows = List().ToList();
        if (!rows.Remove(expected)) throw new InvalidOperationException("The selected address changed. Reopen the connection list.");
        Write(rows);
    }

    private FileStream Lock()
    {
        var path = FilePath + ".lock";
        if (new FileInfo(path).LinkTarget != null) throw new IOException("The address lock cannot be a symbolic link.");
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    private void Write(IReadOnlyList<GatewayBookmark> items)
    {
        var json = JsonSerializer.Serialize(items, Json);
        if (Encoding.UTF8.GetByteCount(json) > MaxBytes) throw new InvalidOperationException("The address list is full.");
        Profile.WriteAtomic(FilePath, json);
    }
}
