using System.Net;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private static FallbackEndpoint Spare(string model = "standby", string variable = "") =>
        new(ProviderKind.Responses, "https://alternate.example/v1", model, variable);

    private static Task<ChatMessage> Unavailable() =>
        Task.FromException<ChatMessage>(new HttpRequestException("Temporary failure", null, HttpStatusCode.ServiceUnavailable));

    [Fact]
    public void FallbackSettingsHaveValueEqualityAndRequireIndependentCredentials()
    {
        var settings = _host.Settings with { KeyVariable = "PRIMARY_CREDENTIAL", Fallbacks = new(Spare(), Spare("next")) };
        _host.Configure(settings);
        Assert.Equal(settings, _profile.Load());
        _host.RememberSession(null);
        _host.Configure(_host.Settings with { OutputTokens = 1024 });
        Assert.Equal(settings.Fallbacks, _profile.Load().Fallbacks);
        foreach (var invalid in new FallbackPlan[]
        {
            new(Spare(variable: "primary_credential")),
            new(Spare(), Spare()),
            new(Spare("untrusted\nmodel")),
            new(Spare() with { BaseUrl = "http://insecure.example" }),
            new(Spare() with { BaseUrl = "https://bad.example?token=abc" }),
            new(Spare(), Third: Spare("last"))
        })
            Assert.Throws<ArgumentException>(() => _host.Configure(settings with { Fallbacks = invalid }));
    }

    [Fact]
    public async Task FallbackApprovalIsBoundToOneTurnAndActualModelsAreMetered()
    {
        string variable = "HERMES_TEST_" + Guid.NewGuid().ToString("N");
        string key = Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, key);
        try
        {
            _host.Configure(_host.Settings with { Fallbacks = new(Spare(variable: variable)) }, "temporary-primary");
            var chat = _host.CreateChat();
            var requests = new List<ApprovalRequest>();
            var callbacks = new TurnCallbacks(Approve: (request, _) =>
            {
                Assert.Single(_routes);
                requests.Add(request);
                return Task.FromResult(true);
            }) { OfferFallbacks = true };
            int step = 0;
            _provider.Respond = (_, _) => ++step switch
            {
                1 => Task.FromResult(new ChatMessage("assistant", "", [new ToolCall("list", "skills_list", "{}")])),
                2 => Unavailable(),
                _ => Task.FromResult(new ChatMessage("assistant", "Complete"))
            };
            await _host.SendAsync(chat.Id, "One", callbacks, cancellationToken: Token);
            await _host.SendAsync(chat.Id, "Two", callbacks, cancellationToken: Token);
            var prompt = Assert.Single(requests);
            Assert.Equal("provider_fallback", prompt.ToolName);
            Assert.Contains("https://alternate.example/v1", prompt.Details);
            Assert.Contains("standby", prompt.Details);
            Assert.DoesNotContain(key, prompt.Details);
            Assert.DoesNotContain("temporary-primary", prompt.Details);
            Assert.Equal(["local", "standby", "local"], _routes.Select(r => r.Model));
            Assert.Equal(["temporary-primary", key, "temporary-primary"], _routes.Select(r => r.ApiKey));
            Assert.DoesNotContain(key, File.ReadAllText(_profile.SettingsPath));
            Assert.Single(_host.Store.Messages(chat.Id), m => m.Role == "tool");
            var metered = _host.Store.Usage().Models;
            Assert.Equal(1, metered.Single(m => m.Model == "standby").Requests);
            Assert.Equal(2, metered.Single(m => m.Model == "local").Requests);
            Assert.Equal("local", _host.Store.Get(chat.Id)!.Model);
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task FallbackNeverRunsInNonInteractiveOrScopedTurns(bool unattended, bool scoped, bool interactive)
    {
        _host.Configure(_host.Settings with { Fallbacks = new(Spare()) });
        int approvals = 0;
        var callbacks = new TurnCallbacks(Approve: (_, _) => Task.FromResult(++approvals > 0)) { OfferFallbacks = interactive };
        _provider.Respond = (_, _) => Unavailable();
        await Assert.ThrowsAsync<HttpRequestException>(() => _host.SendAsync(_host.CreateChat().Id, "No alternate", callbacks,
            cancellationToken: Token, unattended: unattended, workspaceOnly: scoped, accessOverride: AccessMode.Chat));
        Assert.Single(_routes);
        Assert.Equal(0, approvals);
    }

    [Fact]
    public async Task FallbackRechecksSettingsAfterApprovalAndNeverReusesTemporaryKey()
    {
        var settings = _host.Settings with { Fallbacks = new(Spare()) };
        _host.Configure(settings, "parent-secret");
        _provider.Respond = (_, _) => _routes.Last().Model == "local" ? Unavailable() : Task.FromResult(new ChatMessage("assistant", "OK"));
        var chat = _host.CreateChat();
        await _host.SendAsync(chat.Id, "First", new(Approve: Allow) { OfferFallbacks = true }, cancellationToken: Token);
        Assert.Null(_routes.Last().ApiKey);
        var callbacks = new TurnCallbacks(Approve: (_, _) =>
        {
            _host.Configure(settings with { Fallbacks = null });
            return Task.FromResult(true);
        }) { OfferFallbacks = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.SendAsync(chat.Id, "Second", callbacks, cancellationToken: Token));
        Assert.Equal(["local", "standby", "local"], _routes.Select(r => r.Model));
    }

    [Fact]
    public async Task FallbackCredentialCannotAliasTemporaryOrPinnedApiKeys()
    {
        var variable = "ROUTE_TEST_" + Guid.NewGuid().ToString("N");
        var key = Guid.NewGuid().ToString();
        Environment.SetEnvironmentVariable(variable, key);
        try
        {
            _host.Configure(_host.Settings with { Fallbacks = new(Spare(variable: variable)) }, key);
            _provider.Respond = (_, _) => Unavailable();
            await Assert.ThrowsAsync<HttpRequestException>(() => _host.SendAsync(_host.CreateChat().Id, "Stay here",
                new(Approve: Allow) { OfferFallbacks = true }, cancellationToken: Token));
            Assert.Single(_routes);
            _host.Configure(_host.Settings, "");
            Assert.Throws<InvalidOperationException>(() => _host.PinApiSettings(_host.Settings, [key]));
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Fact]
    public async Task FallbackDoesNotApplyToChildCalls()
    {
        _host.Configure(_host.Settings with { Fallbacks = new(Spare()) });
        var approvals = new List<string>();
        var callbacks = new TurnCallbacks(Approve: (request, _) =>
        {
            approvals.Add(request.ToolName);
            return Task.FromResult(true);
        }) { OfferFallbacks = true };
        _provider.Respond = (rows, _) => rows[^1].Content switch
        {
            "Parent task" => Task.FromResult(new ChatMessage("assistant", "",
                [new ToolCall("d", "delegate_task", """{"tasks":[{"goal":"Inspect A"}]}""")])),
            _ when rows[^1].Content.StartsWith("Inspect", StringComparison.Ordinal) => Unavailable(),
            _ => Task.FromResult(new ChatMessage("assistant", "The child was unavailable."))
        };
        await _host.SendAsync(_host.CreateChat(workspace: _workspace).Id, "Parent task", callbacks, cancellationToken: Token);
        Assert.Contains("delegate_task", approvals);
        Assert.DoesNotContain("provider_fallback", approvals);
        Assert.DoesNotContain(_routes, route => route.Model == "standby");
    }
}
