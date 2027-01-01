using System.Net;
using System.Net.Sockets;

namespace Hermes.Application.Tests;

public sealed partial class HubTransportTests
{
    [Fact]
    public void TransportDisablesAmbientAuthorityAndUnreviewedHops()
    {
        using var settings = HubTransport.CreateHandler(Allowed);
        Assert.False(settings.UseCookies);
        Assert.False(settings.UseProxy);
        Assert.False(settings.PreAuthenticate);
        Assert.False(settings.AllowAutoRedirect);
        Assert.Null(settings.Proxy);
        Assert.Null(settings.Credentials);
        Assert.Null(settings.DefaultProxyCredentials);
        Assert.Null(settings.ActivityHeadersPropagator);
        Assert.Null(settings.SslOptions.RemoteCertificateValidationCallback);
        Assert.Null(settings.SslOptions.ClientCertificates);
        Assert.Equal(DecompressionMethods.None, settings.AutomaticDecompression);
        Assert.Equal(TimeSpan.FromSeconds(15), settings.ConnectTimeout);
        Assert.Equal(TimeSpan.Zero, settings.PooledConnectionLifetime);
        Assert.Equal(0, settings.MaxResponseDrainSize);
        Assert.Equal(32, settings.MaxResponseHeadersLength);
        Assert.NotNull(settings.ConnectCallback);
        Assert.NotNull(settings.PlaintextStreamFilter);
    }

    [Theory]
    [InlineData(Host, 80)]
    [InlineData(Storage, 8443)]
    [InlineData("HUGGINGFACE.CO", 443)]
    [InlineData("huggingface.co.", 443)]
    [InlineData("huggingface.co.example", 443)]
    [InlineData("hf.co", 443)]
    [InlineData("other.aws.cdn.hf.co", 443)]
    [InlineData("localhost", 443)]
    [InlineData("metadata.google.internal", 443)]
    [InlineData("127.0.0.1", 443)]
    [InlineData("::1", 443)]
    public async Task DeniedAuthorityCannotReachTheResolver(string host, int port)
    {
        bool contacted = false;
        await Assert.ThrowsAsync<IOException>(() => HubTransport.ConnectAsync(new DnsEndPoint(host, port), Allowed,
            (_, _) => { contacted = true; return Task.FromResult(Array.Empty<IPAddress>()); },
            (_, _) => throw new InvalidOperationException(), Token).AsTask());
        Assert.False(contacted);
    }

    [Theory]
    [InlineData("127.4.3.2")]
    [InlineData("0.0.0.0")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.5.1")]
    [InlineData("172.16.0.1")]
    [InlineData("10.0.0.1")]
    [InlineData("192.168.9.9")]
    [InlineData("192.0.2.1")]
    [InlineData("168.63.129.16")]
    [InlineData("fc00::1")]
    [InlineData("fe80::1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("2001:db8::1")]
    [InlineData("2002:7f00:1::1")]
    public async Task SingleOrMixedPrivateResolutionCannotConnect(string address)
    {
        int dialed = 0;
        var denied = IPAddress.Parse(address);
        foreach (var host in new[] { Host, Storage })
            foreach (var set in new IPAddress[][] { [], [denied], [IPAddress.Parse("8.8.8.8"), denied] })
            {
                await Assert.ThrowsAsync<HttpRequestException>(() => HubTransport.ConnectAsync(
                    new DnsEndPoint(host, 443), Allowed, (_, _) => Task.FromResult(set),
                    (_, _) => { dialed++; return ValueTask.FromResult(Stream.Null); }, Token).AsTask());
            }
        Assert.Equal(0, dialed);
    }

    [Theory]
    [InlineData(Host)]
    [InlineData(Storage)]
    public async Task PinResolvedAddressOnlyOnceAndCheckAuthorizationAgainAfterDns(string host)
    {
        var addresses = new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse("2606:4700:4700::1111") };
        var endpoint = new DnsEndPoint(host, 443);
        int lookedUp = 0;
        List<IPEndPoint> attempts = [];
        Task<IPAddress[]> Resolve(string name, CancellationToken token)
        {
            Assert.Equal(host, name);
            lookedUp++;
            return Task.FromResult(lookedUp == 1 ? addresses : [IPAddress.Loopback]);
        }
        ValueTask<Stream> Dial(IPEndPoint selected, CancellationToken token)
        {
            attempts.Add(selected);
            if (attempts.Count == 1) throw new SocketException((int)SocketError.ConnectionRefused);
            return ValueTask.FromResult(Stream.Null);
        }
        var result = await HubTransport.ConnectAsync(endpoint, Allowed, Resolve, Dial, Token);
        Assert.Same(Stream.Null, result);
        Assert.Equal(1, lookedUp);
        Assert.Equal(addresses.Select(address => new IPEndPoint(address, 443)), attempts);
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            HubTransport.ConnectAsync(endpoint, Allowed, Resolve, Dial, Token).AsTask());
        lookedUp = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HubTransport.ConnectAsync(endpoint, () =>
            {
                if (lookedUp > 0) throw new InvalidOperationException();
            }, Resolve, Dial, Token).AsTask());
        Assert.Equal(2, attempts.Count);
    }

    private static void Anonymous(Seen request)
    {
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.True(request.Empty);
        Assert.Equal(HttpVersion.Version11, request.Version);
        Assert.Equal(HttpVersionPolicy.RequestVersionExact, request.Policy);
        Assert.True(request.NoCompression);
        Assert.True(request.NoReuse);
        Assert.Equal("hermes-local-models", request.Agent);
        Assert.Equal(new[] { "Accept", "Accept-Encoding", "Connection", "User-Agent" }, request.HeaderNames.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task SearchAndInspectUseTheExactPublicApiAndNeverFollowPagination()
    {
        using var search = Body("[]"u8.ToArray(), "application/json; charset=utf-8");
        search.Headers.TryAddWithoutValidation("Link", "<https://other.invalid/private>; rel=next");
        search.Headers.TryAddWithoutValidation("Set-Cookie", "fixture=never-send");
        using var inspect = Body("{}"u8.ToArray(), "application/json");
        using Fixture handler = new(search, inspect);
        HubTransport transport = new(handler);
        Assert.Equal("[]"u8.ToArray(), await transport.SearchAsync("test name-GGUF", Allowed, Token));
        Assert.Equal("{}"u8.ToArray(), await transport.InspectAsync(Repository, Allowed, Token));
        Assert.Equal(2, handler.Calls.Count);
        Assert.All(handler.Calls, request =>
        {
            Anonymous(request);
            Assert.Equal("application/json", request.Media);
        });
        Assert.Equal("https://huggingface.co/api/models?search=test%20name-GGUF&filter=gguf&sort=downloads&direction=-1&limit=20",
            handler.Calls[0].Url);
        Assert.Equal($"https://{Host}/api/models/{Repository}?blobs=true", handler.Calls[1].Url);
    }

    [Theory]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    public async Task ExactRedirectKeepsSignedBytesAndDoesNotForwardState(HttpStatusCode status)
    {
        using Fixture handler = new(Redirect(status), Body(Bytes));
        using MemoryStream output = new();
        List<long> progress = [];
        await Copy(new HubTransport(handler), output, progress: progress.Add);
        Assert.Equal(Bytes, output.ToArray());
        Assert.Equal(new[] { Bytes.LongLength }, progress);
        Assert.Equal(2, handler.Calls.Count);
        Assert.All(handler.Calls, request =>
        {
            Anonymous(request);
            Assert.Equal("application/octet-stream", request.Media);
        });
        Assert.Equal($"https://{Host}/{Repository}/resolve/{Commit}/{FileName}", handler.Calls[0].Url);
        Assert.Equal(Delivery, handler.Calls[1].Url);
    }
}
