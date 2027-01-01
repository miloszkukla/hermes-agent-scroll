using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Hermes.Context;

namespace Hermes.Web;

internal static class WebAddress
{
    // Nested query strings can put a sensitive assignment inside a benign outer value.
    private static readonly Regex NestedSecret = new(
        @"(?:^|[?&#;/=\s])(?:[a-z0-9_.-]+[_.-])?(?:api[_-]?key|token|key|secret|password|accessToken|sig|signature|credential)\s*=",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly IPNetwork[] Reserved4 =
    [
        IPNetwork.Parse("0.0.0.0/8"), IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"), IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"), IPNetwork.Parse("192.0.2.0/24"),
        IPNetwork.Parse("192.88.99.0/24"), IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("198.18.0.0/15"), IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"), IPNetwork.Parse("224.0.0.0/3"),
        IPNetwork.Parse("168.63.129.16/32")
    ];
    private static readonly IPNetwork Public6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] Reserved6 =
    [
        IPNetwork.Parse("2001::/23"), IPNetwork.Parse("2001:db8::/32"),
        IPNetwork.Parse("2002::/16"), IPNetwork.Parse("3fff::/20")
    ];

    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? !Reserved4.Any(range => range.Contains(address))
            : address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0 &&
                Public6.Contains(address) && !Reserved6.Any(range => range.Contains(address));
    }

    internal static bool CanResolve(string host)
    {
        host = host.ToLowerInvariant().TrimEnd('.');
        if (IPAddress.TryParse(host, out var address))
            return IsPublic(address);
        return host.Contains('.') && Uri.CheckHostName(host) == UriHostNameType.Dns &&
            host is not ("metadata.goog" or "home.arpa") &&
            !host.EndsWith(".localhost", StringComparison.Ordinal) && !host.EndsWith(".local", StringComparison.Ordinal) &&
            !host.EndsWith(".onion", StringComparison.Ordinal) && !host.EndsWith(".internal", StringComparison.Ordinal) &&
            !host.EndsWith(".home.arpa", StringComparison.Ordinal);
    }

    internal static bool CarriesCredentials(string text, IReadOnlyList<string> secrets)
    {
        for (var pass = 0; pass <= 4; pass++)
        {
            if (text.Any(char.IsControl) || NestedSecret.IsMatch(text) || SecretRedactor.Redact(text, secrets) != text)
                return true;
            if (!text.Contains('%'))
                return false;
            var decoded = Uri.UnescapeDataString(text);
            if (decoded == text)
                return false;
            text = decoded;
        }
        // Reject inputs wrapped in more encoding layers than we can inspect.
        return true;
    }

    internal static Uri? Page(string input, WebConfiguration config, IReadOnlyList<string> secrets)
    {
        if (input.Length is 0 or > 2048 || input.Contains('\\') || CarriesCredentials(input, secrets) ||
            !Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || !CanResolve(uri.IdnHost) ||
            !config.AllowsHost(uri.IdnHost) || uri.AbsoluteUri.Length > 2048 || CarriesCredentials(uri.AbsoluteUri, secrets))
            return null;
        return uri.Fragment.Length == 0 ? uri : new Uri(uri.GetLeftPart(UriPartial.Query));
    }

    internal static HttpMessageHandler Handler(Uri? searchEndpoint)
    {
        var localSearch = searchEndpoint?.IsLoopback == true;
        return new SocketsHttpHandler
        {
            UseCookies = false,
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            MaxResponseHeadersLength = 32,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            ActivityHeadersPropagator = null,
            ConnectCallback = (context, token) =>
            {
                var endpoint = context.DnsEndPoint;
                var loopback = localSearch && endpoint.Port == searchEndpoint!.Port &&
                    endpoint.Host.Equals(searchEndpoint.IdnHost, StringComparison.OrdinalIgnoreCase);
                return ConnectAsync(endpoint, loopback, Dns.GetHostAddressesAsync, DialAsync, token);
            }
        };
    }

    // Validate the entire answer set and dial those exact IPs. The request URI stays intact for TLS and Host.
    internal static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, bool localSearch,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> dial, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var addresses = IPAddress.TryParse(endpoint.Host, out var literal)
            ? [literal]
            : await resolve(endpoint.Host, token).ConfigureAwait(false);
        if (addresses.Length == 0 || addresses.Any(ip => localSearch ? !IPAddress.IsLoopback(ip) : !IsPublic(ip)))
            throw new HttpRequestException("The host does not resolve exclusively to permitted network addresses.");

        foreach (var ip in addresses.Distinct().Take(8))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await dial(new IPEndPoint(ip, endpoint.Port), token).ConfigureAwait(false);
            }
            catch (SocketException) { }
        }
        throw new HttpRequestException("The approved host could not be reached.");
    }

    private static async ValueTask<Stream> DialAsync(IPEndPoint endpoint, CancellationToken token)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
