using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using Hermes.Core;
using Hermes.Gateway;

namespace Hermes.SessionServer.Tests;

public sealed class GatewayIntegrationTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task GrantsRequireAuthenticationAndUpgradeExactlyOnce()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            GatewayClient.GetNativeGrantAsync(api.Origin, "wrong", Token));
        var grant = await GatewayClient.GetNativeGrantAsync(api.Origin, LocalApi.Token, Token);
        var url = new Uri(grant.GetProperty("url").GetString()!);
        var ticket = grant.GetProperty("ticket").GetString()!;
        Assert.Empty(url.Query);
        await using var client = new GatewayClient();
        await client.ConnectAsync(url, ticket, Token);
        Assert.Equal(api.Registry.ProfileId, client.ProfileId);
        await using var replayed = new GatewayClient();
        var error = await Assert.ThrowsAsync<IOException>(() => replayed.ConnectAsync(url, ticket, Token));
        Assert.DoesNotContain(ticket, error.ToString());
    }

    [Theory]
    [InlineData("Origin", "https://example.test")]
    [InlineData("Host", "example.test")]
    [InlineData("X-Forwarded-Host", "example.test")]
    public async Task GrantRejectsBrowserOriginsAndForwarding(string field, string value)
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", LocalApi.Token);
        http.DefaultRequestHeaders.Add(field, value);
        using var result = await http.PostAsync(new Uri(api.Origin, "api/gateway/attach"), null, Token);
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
    }

    [Fact]
    public async Task UpgradeRejectsMissingTicketAndBrowserOrigin()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var grant = await GatewayClient.GetNativeGrantAsync(api.Origin, LocalApi.Token, Token);
        var url = new Uri(grant.GetProperty("url").GetString()!);
        using var bare = new ClientWebSocket();
        bare.Options.AddSubProtocol("hermes-gateway-v1");
        await Assert.ThrowsAsync<WebSocketException>(() => bare.ConnectAsync(url, Token));
        using var browser = new ClientWebSocket();
        browser.Options.SetRequestHeader("Origin", "https://example.test");
        browser.Options.AddSubProtocol("hermes-gateway-v1");
        browser.Options.AddSubProtocol("hermes-gateway-ticket." + grant.GetProperty("ticket").GetString());
        await Assert.ThrowsAsync<WebSocketException>(() => browser.ConnectAsync(url, Token));
    }

    [Fact]
    public async Task NativeTurnStreamsToViewersAndSurvivesReconnect()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var chat = await client.CreateAsync(cancellationToken: Token);
        await using var observer = await api.ConnectAsync();
        var observed = new Events(observer);
        await observer.ResumeAsync(chat.Id, Token);
        var receipt = await client.SubmitAsync(chat.Id, "first", "my-submission", Token);
        Assert.Equal("started", receipt.Status);
        Assert.NotEqual(receipt.SubmissionId, receipt.AdmissionId);
        var terminal = await events.NextAsync("message.complete");
        Assert.Equal("Hello world.", terminal.Text);
        Assert.Equal("complete", terminal.Payload.GetProperty("status").GetString());
        Assert.Equal(receipt.AdmissionId, terminal.ReceiptId);
        Assert.Equal(terminal.Text, (await observed.NextAsync("message.complete")).Text);
        var history = events.All.ToArray();
        Assert.Equal(Enumerable.Range(1, history.Length).Select(i => (long?)i), history.Select(e => e.Sequence));
        Assert.Equal("Hello world.", string.Concat(history.Where(e => e.Type == "message.delta").Select(e => e.Text)));
        Assert.Equal("completed", (await client.ReceiptAsync(receipt, Token)).Outcome);

        await client.ReconnectAsync(Token);
        var snapshot = (await events.NextAsync("session.snapshot")).Snapshot!;
        Assert.Equal(chat.Id, snapshot.Id);
        Assert.Equal(["first", "Hello world."], snapshot.Messages.Select(m => m.Content));
        Assert.False(snapshot.IsRunning);
        Assert.Empty(snapshot.Pending);
        Assert.Empty(snapshot.Prompts);
        Assert.Equal(chat.Id, Assert.Single(await client.ListAsync(cancellationToken: Token)).Id);
        var model = Assert.Single(api.Provider.Calls);
        Assert.Empty(model.Tools);
        Assert.DoesNotContain(model.Messages, m => m.Content.Contains("private-instructions"));
    }

    [Fact]
    public async Task ReusedDesktopProfileDoesNotAuthorizeItsChatsOrWorkspace()
    {
        await using var api = new LocalApi();
        var privateChat = api.Host.CreateChat("Private chat", api.Workspace);
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        Assert.Empty(await client.ListAsync(cancellationToken: Token));
        Assert.Null(api.Registry.Get(privateChat.Id));
        Assert.Throws<KeyNotFoundException>(() => api.Registry.Delete(privateChat.Id));
        await Assert.ThrowsAsync<GatewayRpcException>(() => client.ResumeAsync(privateChat.Id, Token));
        await Assert.ThrowsAsync<GatewayRpcException>(() => client.CreateAsync(api.Workspace, cancellationToken: Token));
        await Assert.ThrowsAsync<GatewayRpcException>(() => client.RequestAsync("session.create",
            new { source = "gui", profile = "different" }, Token));
        await Assert.ThrowsAsync<GatewayRpcException>(() => client.RequestAsync("session.create",
            new { source = "gui", yolo = true }, Token));
        Assert.NotNull(api.Host.Store.Get(privateChat.Id));
    }
}
