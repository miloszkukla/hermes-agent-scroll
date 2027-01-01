using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Hermes.Gateway;

internal interface IGatewayBootstrap
{
    Task<GatewayDial> AttachAsync(bool reconnect, CancellationToken cancellationToken);
}

public sealed partial class GatewayClient
{
    /// <summary>
    /// Attach to the native .NET API on loopback. A bearer token is used only for the HTTP
    /// grant request. The WebSocket always uses a fresh one-use ticket.
    /// </summary>
    public Task ConnectNativeAsync(Uri origin, string bearerToken, CancellationToken cancellationToken = default) =>
        OpenAsync(new NativeGateway(origin, bearerToken), null, false, cancellationToken);

    /// <summary>Obtain a CLI-compatible private grant. Never log the returned ticket or protocols.</summary>
    public static async Task<JsonElement> GetNativeGrantAsync(Uri origin, string bearerToken,
        CancellationToken cancellationToken = default)
    {
        if (!origin.IsAbsoluteUri || !origin.IsLoopback || origin.Scheme is not ("http" or "https") ||
            origin.UserInfo != "" || origin.AbsolutePath != "/" || origin.Query != "" || origin.Fragment != "")
            throw new ArgumentException("Supply only the loopback HTTP or HTTPS API origin.", nameof(origin));
        if (string.IsNullOrWhiteSpace(bearerToken) || bearerToken.Length > 8192 ||
            !bearerToken.All(c => c is >= '!' and <= '~'))
            throw new ArgumentException("Provide a valid local API token.", nameof(bearerToken));

        using var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = 64 * 1024
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/api/gateway/attach"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException("The API refused the local gateway grant. Check the API token.");
        if (!response.IsSuccessStatusCode)
            throw new IOException($"The local API could not issue a gateway grant (HTTP {(int)response.StatusCode}).");
        try
        {
            var json = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var grant = JsonSerializer.Deserialize<JsonElement>(json);
            var dial = LocalGateway.Parse(grant);
            if (dial.Endpoint.Host != origin.Host || dial.Endpoint.Port != origin.Port ||
                dial.Endpoint.Scheme != (origin.Scheme == "http" ? "ws" : "wss"))
                throw new InvalidDataException("A local API gateway grant cannot change the requested origin.");
            return grant;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The local API returned an invalid gateway grant.");
        }
    }

    sealed class NativeGateway(Uri origin, string bearerToken) : IGatewayBootstrap
    {
        public async Task<GatewayDial> AttachAsync(bool reconnect, CancellationToken cancellationToken) =>
            LocalGateway.Parse(await GetNativeGrantAsync(origin, bearerToken, cancellationToken).ConfigureAwait(false));
    }
}
