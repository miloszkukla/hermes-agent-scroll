using System.Net;
using System.Net.Sockets;

namespace Hermes.Web.Tests;

public sealed class WebAddressTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("10.2.3.4")]
    [InlineData("100.100.100.200")]
    [InlineData("169.254.169.254")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("192.0.2.1")]
    [InlineData("198.18.1.1")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("168.63.129.16")]
    [InlineData("::1")]
    [InlineData("::ffff:10.20.30.40")]
    [InlineData("::ffff:0:127.0.0.1")]
    [InlineData("fd00:ec2::254")]
    [InlineData("fe80::100")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("2001:db8::1")]
    [InlineData("2002:7f00:1::1")]
    [InlineData("3fff:123::1")]
    public void InternalAndSpecialUseAddressesAreNeverPublic(string address) =>
        Assert.False(WebAddress.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("2606:4700:4700::1111")]
    public void PublicUnicastIsAllowed(string address) =>
        Assert.True(WebAddress.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("file:///local")]
    [InlineData("http://example.org")]
    [InlineData("https://example.org:8080/a")]
    [InlineData("https://user:password@example.org")]
    [InlineData("https://localhost")]
    [InlineData("https://metadata.google.internal")]
    [InlineData("https://metadata.goog/")]
    [InlineData("https://intranet")]
    [InlineData("https://internal.local./")]
    [InlineData("https://2130706433")]
    [InlineData("https://127.1")]
    [InlineData("https://[::ffff:7f00:1]")]
    [InlineData("https://example.org/page?%2574oken=opaque")]
    [InlineData("https://example.org/page?redirect=api_key%253D123456")]
    [InlineData("https://example.org/opaque-provider-key")]
    [InlineData("https://example.org/path%0aevil")]
    public void UnsafeInputNeverReachesTheNetwork(string url) =>
        Assert.Null(WebAddress.Page(url, new(), ["opaque-provider-key"]));

    [Fact]
    public void DomainsUseLabelBoundariesWithBlockPrecedence()
    {
        var config = new WebConfiguration { AllowedDomains = ["example.org"], BlockedDomains = ["private.example.org"] };
        Assert.Null(WebAddress.Page("https://unrelatedexample.org/", config, []));
        Assert.Null(WebAddress.Page("https://private.example.org./", config, []));
        Assert.Null(WebAddress.Page("https://api.private.example.org/", config, []));
        Assert.Equal("https://docs.example.org/K%C3%B6ln?q=one", WebAddress.Page("https://DOCS.example.org/Köln?q=one#next", config, [])!.AbsoluteUri);
    }

    [Fact]
    public async Task MixedDnsAnswersAreRejectedBeforeOpeningAnySocket()
    {
        var dialed = false;
        var endpoint = new DnsEndPoint("site.example.org", 443);
        await Assert.ThrowsAsync<HttpRequestException>(() => WebAddress.ConnectAsync(endpoint, false,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Loopback }),
            (_, _) =>
            {
                dialed = true;
                return ValueTask.FromResult(Stream.Null);
            }, TestContext.Current.CancellationToken).AsTask());
        Assert.False(dialed);
    }

    [Fact]
    public async Task OneResolutionSuppliesTheExactAddressesToDial()
    {
        var lookups = 0;
        var attempts = new List<IPEndPoint>();
        var endpoint = new DnsEndPoint("site.example.org", 443);
        using var connected = await WebAddress.ConnectAsync(endpoint, false, (_, _) =>
        {
            lookups++;
            return Task.FromResult(new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse("1.1.1.1") });
        }, (ip, _) =>
        {
            attempts.Add(ip);
            if (attempts.Count == 1)
                throw new SocketException();
            return ValueTask.FromResult(Stream.Null);
        }, TestContext.Current.CancellationToken);
        Assert.Equal(1, lookups);
        Assert.Equal(new[] { "8.8.8.8:443", "1.1.1.1:443" }, attempts.Select(ip => ip.ToString()));
    }

    [Fact]
    public async Task ExplicitLoopbackSearchCannotResolveToAnExternalAddress()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => WebAddress.ConnectAsync(new DnsEndPoint("localhost", 8080), true,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }),
            (_, _) => throw new InvalidOperationException("The socket must never open."),
            TestContext.Current.CancellationToken).AsTask());
    }
}
