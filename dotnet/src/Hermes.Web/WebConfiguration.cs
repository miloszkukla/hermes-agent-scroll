using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Hermes.Web;

public sealed record WebConfiguration
{
    internal static readonly JsonSerializerOptions Input = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        MaxDepth = 16
    };

    public bool Enabled { get; init; }
    public bool BrowserEnabled { get; init; }
    public string? SearchBackend { get; init; }
    public string ExtractBackend { get; init; } = "direct";
    public string? KeyVariable { get; init; }
    public bool Keyless { get; init; }
    public string? SearxngUrl { get; init; }
    public int ExtractCharLimit { get; init; } = 15_000;
    public int Timeout { get; init; } = 30;
    public bool CacheEnabled { get; init; } = true;
    public int CacheTtlMinutes { get; init; } = 20;
    public string[] AllowedDomains { get; init; } = [];
    public string[] BlockedDomains { get; init; } = [];

    public string ToJson()
    {
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions(Input)
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });
        Parse(json);
        return json;
    }

    public static async Task<WebConfiguration> LoadAsync(string directory, CancellationToken token)
    {
        var file = new FileInfo(Path.Combine(directory, "web.json"));
        if (!file.Exists)
            return new();
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length is <= 0 or > 65_536)
            throw new InvalidDataException();
        var body = await File.ReadAllTextAsync(file.FullName, token).ConfigureAwait(false);
        return Parse(body);
    }

    public static WebConfiguration Parse(string body)
    {
        if (string.IsNullOrWhiteSpace(body) || Encoding.UTF8.GetByteCount(body) > 65_536)
            throw new InvalidDataException("Enter web configuration JSON up to 64 KiB.");
        var config = JsonSerializer.Deserialize<WebConfiguration>(body, Input) ?? throw new JsonException();
        if (config.SearchBackend is not (null or "none" or "brave-free" or "searxng" or "tavily") ||
            config.ExtractBackend is not ("direct" or "none"))
            throw new InvalidDataException("Choose brave-free, tavily, searxng or none for search and direct or none for extraction.");
        if (config.Keyless && (config.SearchBackend != "tavily" || config.KeyVariable != null) ||
            config.KeyVariable != null && (config.SearchBackend is not ("tavily" or "brave-free") ||
                !Regex.IsMatch(config.KeyVariable, @"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z")))
            throw new InvalidDataException("Use a key variable for Brave or Tavily, or select keyless Tavily without a variable.");
        if (config.SearxngUrl != null && (config.SearchBackend != "searxng" || SearchProvider.Searxng(config.SearxngUrl) == null))
            throw new InvalidDataException("Use a public HTTPS or loopback URL with the searxng backend.");
        if (config.Timeout is < 1 or > 120 || config.ExtractCharLimit is < 2_000 or > 90_000 ||
            config.CacheTtlMinutes is < 1 or > 1440)
            throw new InvalidDataException("Use 1–120 seconds, 2,000–90,000 characters and 1–1,440 cache minutes.");
        if (config.AllowedDomains.Concat(config.BlockedDomains).Any(domain =>
            string.IsNullOrEmpty(domain) || !domain.Contains('.') || domain.EndsWith('.') ||
            Uri.CheckHostName(domain) != UriHostNameType.Dns || !domain.All(char.IsAscii)))
            throw new InvalidDataException("Enter ASCII domain names without URL schemes, paths or wildcards.");
        return config;
    }

    public bool AllowsHost(string host)
    {
        host = host.TrimEnd('.');
        bool Match(string domain) => string.Equals(host, domain, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
        return (AllowedDomains.Length == 0 || AllowedDomains.Any(Match)) && !BlockedDomains.Any(Match);
    }
}

internal sealed record SearchProvider(string Backend, Uri Endpoint, string? Key)
{
    internal static Uri? Searxng(string? url)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(url) || url.Length > 2_000 || url.Contains('\\') || WebAddress.CarriesCredentials(url, []) ||
                !Uri.TryCreate(url.TrimEnd('/') + "/search", UriKind.Absolute, out var address) ||
                address.UserInfo.Length != 0 || address.Fragment.Length != 0 || address.Query.Length != 0 ||
                !(address.Scheme == "https" || address.Scheme == "http" && address.IsLoopback) ||
                !address.IsLoopback && !WebAddress.CanResolve(address.IdnHost))
                return null;
            return address;
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    internal static SearchProvider? Resolve(WebConfiguration config, List<string> warnings)
    {
        if (config.SearchBackend is null or "none")
            return null;
        if (config.SearchBackend == "searxng")
        {
            var url = config.SearxngUrl ?? Environment.GetEnvironmentVariable("SEARXNG_URL");
            if (Searxng(url) is not { } address)
            {
                warnings.Add("Web search needs an HTTPS or loopback SearXNG URL in web.json or SEARXNG_URL.");
                return null;
            }
            return new("searxng", address, null);
        }

        var brave = config.SearchBackend == "brave-free";
        var variable = config.KeyVariable ?? (brave ? "BRAVE_SEARCH_API_KEY" : "TAVILY_API_KEY");
        var key = config.Keyless ? null : Environment.GetEnvironmentVariable(variable);
        if (!config.Keyless && (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl)))
        {
            warnings.Add($"Web search needs environment variable {variable}.");
            return null;
        }
        var endpoint = brave ? "https://api.search.brave.com/res/v1/web/search" : "https://api.tavily.com/search";
        return new(config.SearchBackend, new Uri(endpoint), key);
    }
}
