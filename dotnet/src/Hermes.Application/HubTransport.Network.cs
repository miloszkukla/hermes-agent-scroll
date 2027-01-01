using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Hermes.Web;

namespace Hermes.Application;

internal sealed partial class HubTransport
{
    private HttpMessageInvoker Client(Action authorize, CancellationToken token) =>
        _fixture == null
            ? new HttpMessageInvoker(CreateHandler(() => Check(authorize, token)))
            : new HttpMessageInvoker(_fixture, disposeHandler: false);

    // Every hop owns an independent connection. A stale connection or protocol
    // negotiation error must never cause a second send of a signed delivery URL.
    internal static SocketsHttpHandler CreateHandler(Action authorize)
    {
        int connected = 0;
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            Proxy = null,
            Credentials = null,
            DefaultProxyCredentials = null,
            PreAuthenticate = false,
            AutomaticDecompression = DecompressionMethods.None,
            ActivityHeadersPropagator = null,
            MaxResponseHeadersLength = 32,
            MaxResponseDrainSize = 0,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            ConnectCallback = (context, token) =>
            {
                if (Interlocked.Exchange(ref connected, 1) != 0) throw Unavailable();
                return ConnectAsync(context.DnsEndPoint, authorize, Dns.GetHostAddressesAsync, DialAsync, token);
            },
            PlaintextStreamFilter = (context, token) =>
            {
                // Check once more after DNS, TCP and TLS, before writing the request.
                Check(authorize, token);
                return ValueTask.FromResult(context.PlaintextStream);
            }
        };
    }

    internal static ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, Action authorize,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> dial, CancellationToken token)
    {
        if (endpoint.Host is not (Hub or Delivery) || endpoint.Port != 443) throw Unavailable();
        Check(authorize, token);
        return WebAddress.ConnectAsync(endpoint, false, resolve, (address, ct) =>
        {
            Check(authorize, ct);
            return dial(address, ct);
        }, token);
    }

    private static async ValueTask<Stream> DialAsync(IPEndPoint address, CancellationToken token)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(address, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMessageInvoker client, Uri url, string mediaType,
        Action authorize, CancellationToken token)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, url)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        request.Headers.UserAgent.ParseAdd("hermes-local-models");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        request.Headers.ConnectionClose = true;
        Check(authorize, token);
        // Invoker returns on response headers, leaving the body to the bounded reader.
        return await NetworkAsync(ct => client.SendAsync(request, ct), _headers, token).ConfigureAwait(false);
    }

    private static async Task<T> NetworkAsync<T>(Func<CancellationToken, Task<T>> start, TimeSpan timeout,
        CancellationToken token) where T : IDisposable
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        Task<T>? pending = null;
        try
        {
            limit.Token.ThrowIfCancellationRequested();
            pending = start(limit.Token);
            var result = await pending.WaitAsync(limit.Token).ConfigureAwait(false);
            limit.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception)
        {
            // HTTP and TLS exceptions can contain signed locations or remote diagnostics.
            if (pending != null) _ = DiscardAsync(pending);
            token.ThrowIfCancellationRequested();
            if (limit.IsCancellationRequested) throw TimedOut();
            throw Unavailable();
        }
    }

    private static async Task DiscardAsync<T>(Task<T> late)
    {
        try { if (await late.ConfigureAwait(false) is IDisposable result) result.Dispose(); }
        catch (Exception) { }
    }
}
