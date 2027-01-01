using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace Hermes.LocalModels.Tests;

public sealed partial class LocalServerTests
{
    [Fact]
    public async Task ForeignListenerAtStartupReceivesNoCredentialOrRequestBytes()
    {
        var options = Options("occupied");
        await Assert.ThrowsAsync<InvalidOperationException>(() => LocalServer.StartAsync(options, _ => { }, Token));
        Assert.True(File.Exists(options.ModelPath + ".connected"));
        Assert.False(File.Exists(options.ModelPath + ".leak"));
        var metadata = Metadata(options);
        Assert.True(Exited(metadata.Pid));
        Assert.False(Directory.Exists(metadata.Directory));
        int listener = int.Parse(File.ReadAllText(options.ModelPath + ".child"));
        await WaitForAsync(() => Exited(listener));
    }

    [Fact]
    public async Task ReplacementCannotReceiveARealChatEvenWhileTheLaunchedProcessStaysAlive()
    {
        var options = Options("replace");
        await using var server = await LocalServer.StartAsync(options, _ => { }, Token);
        await WaitForAsync(() => File.Exists(options.ModelPath + ".child"));
        Assert.True(server.IsRunning);
        using var client = server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", server.GetApiKey());
        using var data = new StringContent("synthetic private conversation");
        await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsync("chat/completions", data, Token));
        await WaitForAsync(() => File.Exists(options.ModelPath + ".checked"));
        Assert.False(File.Exists(options.ModelPath + ".leak"));
        await server.StopAsync();
        int replacement = int.Parse(File.ReadAllText(options.ModelPath + ".child"));
        await WaitForAsync(() => Exited(replacement));
    }

    [Fact]
    public async Task ClientIsRestrictedToItsOwnerAndNeverFollowsCrossOriginRequests()
    {
        var options = Options();
        await using var server = await LocalServer.StartAsync(options, _ => { }, Token);
        using var client = server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", server.GetApiKey());
        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        int port = ((IPEndPoint)other.LocalEndpoint).Port;
        foreach (var target in new[] { $"http://127.0.0.1:{port}/v1/models", "/health", "https://example.test/v1/models" })
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(target, Token));
        using var spoof = new HttpRequestMessage(HttpMethod.Get, "models");
        spoof.Headers.Host = "example.test";
        await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(spoof, Token));
        Assert.False(other.Pending());
        Assert.Equal(["denied", "models", "probe"], Trace(options));
    }

    [Fact]
    public async Task UnexpectedExitInvalidatesClientsAndOnlyExplicitRelaunchCreatesANewLease()
    {
        var options = Options("exit-on-signal");
        await using var server = await LocalServer.StartAsync(options, _ => { }, Token);
        var metadata = Metadata(options);
        string previous = server.GetApiKey();
        using var client = server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", previous);
        File.WriteAllText(options.ModelPath + ".stop", "");
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(8), Token);
        AssertClosed(server, metadata);

        using var other = new TcpListener(IPAddress.Loopback, metadata.Port);
        other.Start();
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("models", Token));
        Assert.False(other.Pending());
        Assert.Equal(metadata.Pid, Metadata(options).Pid);

        await using var fresh = await LocalServer.StartAsync(Options(), _ => { }, Token);
        Assert.NotEqual(previous, fresh.GetApiKey());
        Assert.NotEqual(server.BaseUrl, fresh.BaseUrl);
        await server.StopAsync();
        Assert.True(fresh.IsRunning);
    }
}
