using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Hermes.Gateway;

public enum RemoteGatewayAuthentication { SessionToken, Bearer }

/// <summary>Public capability hints from the gateway status route. Only a ticket proves authorization.</summary>
public sealed record RemoteGatewayStatus(Uri BaseUrl, string Version, bool GatewayRunning, bool AuthRequired,
    bool SupportsSessionToken, bool SupportsNativeSignIn)
{
    public RemoteGatewayAuthentication SuggestedAuthentication =>
        SupportsSessionToken && !SupportsNativeSignIn ? RemoteGatewayAuthentication.SessionToken : RemoteGatewayAuthentication.Bearer;
}

public sealed partial class GatewayClient
{
    /// <summary>Validate and normalize a remote gateway URL without connecting or reading credentials.</summary>
    public static Uri ValidateRemoteAddress(Uri baseUrl) => RemoteGateway.Normalize(baseUrl);

    /// <summary>Read the selected gateway's public status without sending a Hermes token.</summary>
    public static async Task<RemoteGatewayStatus> DiscoverRemoteAsync(Uri baseUrl,
        IReadOnlyDictionary<string, string>? proxyHeaders = null, CancellationToken cancellationToken = default)
    {
        var remote = new RemoteGateway(baseUrl, proxyHeaders);
        using var http = RemoteGateway.CreateClient();
        return await remote.StatusAsync(http, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Keep credentials in memory for this endpoint only. Each connection mints a fresh one-use ticket.</summary>
    public Task ConnectRemoteAsync(Uri baseUrl, string token,
        RemoteGatewayAuthentication authentication = RemoteGatewayAuthentication.SessionToken,
        IReadOnlyDictionary<string, string>? proxyHeaders = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        return OpenAsync(new RemoteGateway(baseUrl, proxyHeaders, token, authentication), null, false, cancellationToken);
    }
}

/// <summary>One immutable address and credentials snapshot, including the reverse proxy's path prefix.</summary>
internal sealed class RemoteGateway : IGatewayBootstrap
{
    const string AccessId = "CF-Access-Client-Id";
    const string AccessSecret = "CF-Access-Client-Secret";
    const string ApiKey = "X-Api-Key";
    static readonly JsonSerializerOptions Json = new() { AllowDuplicateProperties = false, MaxDepth = 32 };
    readonly Uri _baseUrl;
    readonly Uri _socket;
    readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);
    readonly string? _token;
    readonly RemoteGatewayAuthentication _authentication;
    bool? _attachedGate;
    byte[]? _lastTicketHash;

    internal RemoteGateway(Uri baseUrl, IReadOnlyDictionary<string, string>? proxyHeaders, string? token = null,
        RemoteGatewayAuthentication authentication = RemoteGatewayAuthentication.SessionToken)
    {
        _baseUrl = Normalize(baseUrl);
        _socket = new UriBuilder(new Uri(_baseUrl, "api/ws")) { Scheme = _baseUrl.Scheme == "https" ? "wss" : "ws" }.Uri;
        if (!Enum.IsDefined(authentication))
            throw new ArgumentOutOfRangeException(nameof(authentication));
        if (token != null && !Secret(token, 8192))
            throw new ArgumentException("Supply a valid remote gateway credential.", nameof(token));
        _token = token;
        _authentication = authentication;
        if (proxyHeaders == null) return;
        foreach (var (name, value) in proxyHeaders)
        {
            if (!(AccessId.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                  AccessSecret.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                  ApiKey.Equals(name, StringComparison.OrdinalIgnoreCase)) ||
                !Secret(value, 4096) || !_headers.TryAdd(name, value))
                throw new ArgumentException("Invalid or duplicate access proxy header.", nameof(proxyHeaders));
        }
        if (_headers.ContainsKey(AccessId) != _headers.ContainsKey(AccessSecret))
            throw new ArgumentException("Supply both Cloudflare Access client headers.", nameof(proxyHeaders));
    }

    static bool Secret(string value, int limit) =>
        !string.IsNullOrEmpty(value) && value.Length <= limit && value.All(c => c is >= '!' and <= '~');

    internal static Uri Normalize(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!address.IsAbsoluteUri || !address.IsWellFormedOriginalString() || address.OriginalString.Length > 2048 ||
            address.Scheme is not ("http" or "https") || address.Port < 1 ||
            address.Scheme == "http" && !(address.Host == "localhost" ||
                IPAddress.TryParse(address.Host, out var host) && IPAddress.IsLoopback(host)) ||
            address.Query != "" || address.Fragment != "" || address.UserInfo != "" ||
            address.OriginalString.IndexOfAny(['\\', '%', '@']) >= 0)
            throw InvalidAddress();
        // Check the original path before System.Uri can collapse a relative segment.
        var raw = address.OriginalString;
        var start = raw.IndexOf('/', raw.IndexOf("://", StringComparison.Ordinal) + 3);
        var path = start == -1 ? "" : raw[start..];
        if (path.Contains("//", StringComparison.Ordinal) || path.Split('/').Any(part => part is "." or "..") ||
            !path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.' or '~'))
            throw InvalidAddress();
        return new Uri(address.GetLeftPart(UriPartial.Authority) + path.TrimEnd('/') + "/");
    }

    static ArgumentException InvalidAddress() =>
        new("Use an HTTPS gateway base URL or loopback HTTP address, with an optional path and no credentials, query or fragment.");

    internal static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 256 * 1024
    };

    internal async Task<RemoteGatewayStatus> StatusAsync(HttpClient http, CancellationToken cancellationToken)
    {
        var status = await SendAsync(http, HttpMethod.Get, "api/status", cancellationToken).ConfigureAwait(false);
        var version = status.String("version");
        if (version is not { Length: > 0 and <= 64 } || version == _token || _headers.ContainsValue(version) ||
            !version.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '+') ||
            status.Get("auth_required").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("The selected endpoint did not return a Hermes gateway status.");
        var required = status.Flag("auth_required");
        return new RemoteGatewayStatus(_baseUrl, version, status.Flag("gateway_running"), required,
            !required || status.Strings("auth_providers").Contains("session-token"),
            required && status.Strings("auth_flows").Contains("native_pkce"));
    }

    public async Task<GatewayDial> AttachAsync(bool reconnect, CancellationToken cancellationToken)
    {
        if (_token == null) throw new InvalidOperationException("A remote login needs a gateway credential.");
        using var http = CreateClient();
        var status = await StatusAsync(http, cancellationToken).ConfigureAwait(false);
        if (reconnect && _attachedGate != status.AuthRequired)
            throw new InvalidDataException("The gateway authentication mode changed. Start a new connection.");
        if (!status.AuthRequired && _authentication == RemoteGatewayAuthentication.Bearer)
            throw new UnauthorizedAccessException("This gateway requires a dashboard session token.");
        // Both issuers accept the stable public subprotocol and a single-use ticket.
        // Older ungated deployments require a reusable token in the URL. Never fall back to that route.
        var path = status.AuthRequired ? "api/auth/ws-ticket" : "api/webapp/socket-ticket?socket=gateway";
        var grant = await SendAsync(http, HttpMethod.Post, path, cancellationToken).ConfigureAwait(false);
        var ticket = grant.String("ticket");
        if (!GatewayConnection.ValidTicket(ticket) || ticket == _token || _headers.ContainsValue(ticket!) ||
            grant.Get("ttl_seconds").ValueKind != JsonValueKind.Undefined && grant.Long("ttl_seconds") is not > 0 ||
            grant.TryGetProperty("url", out _) || grant.TryGetProperty("ws_url", out _) || grant.TryGetProperty("endpoint", out _))
            throw new InvalidDataException("The remote gateway returned an invalid one-use ticket.");
        // An access proxy can incorrectly cache a ticket. Never present the last one twice.
        var digest = SHA256.HashData(Encoding.ASCII.GetBytes(ticket!));
        if (_lastTicketHash != null && digest.AsSpan().SequenceEqual(_lastTicketHash))
            throw new InvalidDataException("The gateway returned the previous ticket. Check the proxy cache settings.");
        _lastTicketHash = digest;
        _attachedGate = status.AuthRequired;
        return new GatewayDial(_socket, ticket!, proxyHeaders: _headers);
    }

    async Task<JsonElement> SendAsync(HttpClient http, HttpMethod method, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(_baseUrl, path));
        request.Headers.Accept.Add(new("application/json"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        foreach (var (name, value) in _headers) request.Headers.Add(name, value);
        if (_token != null)
        {
            if (_authentication == RemoteGatewayAuthentication.SessionToken)
                request.Headers.Add("X-Hermes-Session-Token", _token);
            else
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        }
        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new UnauthorizedAccessException("The remote gateway refused access. Check the credential and proxy settings.");
            if ((int)response.StatusCode is >= 300 and < 400)
                throw new InvalidDataException("The gateway redirected the request. Enter the final gateway address directly.");
            if (method == HttpMethod.Post && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                throw new NotSupportedException("This gateway does not provide one-use WebSocket tickets. Use a ticket-enabled gateway.");
            if (response.StatusCode != HttpStatusCode.OK)
                throw new IOException($"The remote gateway returned HTTP {(int)response.StatusCode}.");
            var data = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var result = JsonSerializer.Deserialize<JsonElement>(data, Json);
            if (result.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The remote gateway did not return a JSON object.");
            return result;
        }
        catch (OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("Timed out contacting the remote gateway.");
        }
        catch (HttpRequestException)
        {
            throw new IOException("Unable to read the remote gateway response. Check the address and TLS certificate.");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The remote gateway did not return a valid status or ticket.");
        }
    }
}
