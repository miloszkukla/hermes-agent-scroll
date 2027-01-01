using Hermes.Portal;
using Hermes.Portal.Tests;
using Hermes.Runtime;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task PortalCredentialsStayInsideTheProfileHandler()
    {
        var inference = new Handler((_, call, _) => Task.FromResult(call.Method == "GET"
            ? Fixture.Reply(new { data = new[] { new { id = "offline" } } })
            : Fixture.Reply(new { choices = new[] { new { message = new { role = "assistant", content = "Portal response" }, finish_reason = "stop" } } })));
        var portal = new NousPortal(Fixture.Login(), inference);
        using var host = new AgentHost(new Profile(_root.FullName, "signed"), options =>
        {
            _routes.Enqueue(options);
            return _provider;
        }, portal: portal);
        var route = host.Settings with { BaseUrl = NousPortal.InferenceBaseUrl, Model = "offline" };
        host.Configure(route);
        Assert.Throws<InvalidOperationException>(() => host.ValidateModel("offline"));
        await portal.SignInAsync(_ => { }, Token);
        host.ValidateModel("offline");
        Assert.Equal("offline", Assert.Single(await host.ModelsAsync(route, token: Token)));
        var chat = host.CreateChat();
        var result = await host.SendAsync(chat.Id, "Hello", cancellationToken: Token);
        Assert.Equal("Portal response", result.Content);
        Assert.Equal(2, inference.Requests.Count);
        Assert.All(inference.Requests, r =>
        {
            Assert.Equal("Bearer " + Fixture.Access, r.Authorization);
            Assert.DoesNotContain(Fixture.Access, r.Body);
        });
        Assert.Empty(_routes);
        string config = File.ReadAllText(host.Profile.SettingsPath);
        Assert.DoesNotContain(Fixture.Refresh, config);
        Assert.DoesNotContain(Fixture.Access, config);
        Assert.DoesNotContain(Fixture.PrivateCode, config);
        foreach (var row in host.Store.Messages(chat.Id))
            Assert.DoesNotContain(Fixture.Access, row.Content);

        host.ConfigureTemporary(route, "explicit-key");
        await host.SendAsync(chat.Id, "Override", cancellationToken: Token);
        Assert.Equal("explicit-key", Assert.Single(_routes).ApiKey);
        host.ConfigureTemporary(route with { BaseUrl = "https://other.invalid/v1" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.SendAsync(chat.Id, "Blocked", cancellationToken: Token));
        host.ChooseChatModel(host.ReviewProvider(chat.Id), "offline", confirmProvider: true);
        await host.SendAsync(chat.Id, "Other provider", cancellationToken: Token);
        Assert.Null(_routes.Last().ApiKey);
        Assert.Equal(2, inference.Requests.Count);
        host.ConfigureTemporary(route with { Protocol = ProviderKind.Responses });
        Assert.Throws<InvalidOperationException>(() => host.ValidateModel("offline"));
        host.ConfigureTemporary(route);
        portal.SignOut();
        Assert.Throws<InvalidOperationException>(() => host.ValidateModel("offline"));
        using var reopened = new AgentHost(host.Profile);
        Assert.False(reopened.Portal.IsSignedIn);
        Assert.Throws<InvalidOperationException>(() => reopened.ValidateModel("offline"));
    }
}
