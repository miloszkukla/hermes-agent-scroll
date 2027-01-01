using System.Net;
using System.Net.Sockets;

namespace Hermes.LocalModels;

internal sealed partial class LocalServer
{
    internal HttpClient CreateClient()
    {
        if (!IsRunning) throw new InvalidOperationException("The selected local model is no longer running.");
        return Client();
    }

    private HttpClient Client()
    {
        var sockets = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            MaxResponseHeadersLength = 16,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ConnectCallback = ConnectAsync
        };
        return new HttpClient(new LocalOnlyHandler(this, sockets))
        {
            BaseAddress = new Uri(BaseUrl + "/"),
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private sealed class LocalOnlyHandler(LocalServer owner, HttpMessageHandler transport) : DelegatingHandler(transport)
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token) =>
            throw new NotSupportedException("Local model requests require asynchronous ownership verification.");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var uri = request.RequestUri;
            if (uri == null || uri.Scheme != "http" || uri.Host != "127.0.0.1" || uri.Port != owner._port ||
                uri.UserInfo.Length != 0 || !uri.AbsolutePath.StartsWith("/v1/", StringComparison.Ordinal) ||
                request.Headers.Host != null)
                throw new HttpRequestException("The request does not target the selected local model.");
            lock (owner._gate)
                if (!owner.Alive()) throw new HttpRequestException("The local model is no longer running.");
            request.Version = HttpVersion.Version11;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, owner._ended.Token);
            return await base.SendAsync(request, linked.Token).ConfigureAwait(false);
        }
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        if (context.DnsEndPoint.Host != "127.0.0.1" || context.DnsEndPoint.Port != _port)
            throw new HttpRequestException("Unexpected local server address.");
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, _port, token).ConfigureAwait(false);
            int localPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
            // connect() may finish before accept(). Never give HTTP a writable stream until the
            // actual accepted socket and the private listener are both held by this launch.
            for (int attempt = 0; attempt < 60; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if (OwnsConnection(localPort, token))
                    return new NetworkStream(socket, ownsSocket: true);
                await Task.Delay(20, token).ConfigureAwait(false);
            }
            throw new HttpRequestException("Could not verify local server socket ownership.");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private bool OwnsConnection(int localPort, CancellationToken token)
    {
        int pid;
        lock (_gate)
        {
            if (!Alive()) return false;
            pid = _process!.Id;
        }
        string process = $"/proc/{pid}";
        if (new FileInfo(process + "/exe").LinkTarget != _options.Executable) return false;
        string server = $"0100007F:{_port:X4}", client = $"0100007F:{localPort:X4}";
        string? listener = null, accepted = null;
        foreach (var line in File.ReadLines("/proc/net/tcp").Take(65536))
        {
            token.ThrowIfCancellationRequested();
            if (!line.Contains(server, StringComparison.Ordinal)) continue;
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 10 || fields[1] != server || fields[9] == "0") continue;
            if (fields[3] == "0A") listener = $"socket:[{fields[9]}]";
            if (fields[3] == "01" && fields[2] == client) accepted = $"socket:[{fields[9]}]";
            if (listener != null && accepted != null) break;
        }
        if (listener == null || accepted == null) return false;
        foreach (string file in Directory.EnumerateFiles(process + "/fd").Take(65536))
        {
            token.ThrowIfCancellationRequested();
            var link = new FileInfo(file).LinkTarget;
            if (link == listener) listener = null;
            if (link == accepted) accepted = null;
            if (listener == null && accepted == null)
            {
                lock (_gate) return Alive() && _process!.Id == pid;
            }
        }
        return false;
    }
}
