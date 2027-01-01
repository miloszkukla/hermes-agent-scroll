using System.Net;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Cli.Tests;

public sealed class FallbackTests
{
    private const string Routes = """
        {"first":{"protocol":"Responses","baseUrl":"https://fallback.example/v1","model":"standby"}}
        """;

    [Fact]
    public async Task FallbackSettingsRoundTripAndRequireInteractiveConsent()
    {
        using var f = new CliFixture();
        await f.Ok("config", "set", "fallbacks", Routes);
        var saved = (await f.Ok("config", "get", "fallbacks", "--json")).Json;
        Assert.Equal("standby", saved.GetProperty("first").GetProperty("model").GetString());
        f.Answer = (request, _) => request.Options.Model == "standby" ? Task.FromResult(new ChatMessage("assistant", "Second route")) :
            Task.FromException<ChatMessage>(new HttpRequestException("Temporary failure", null, HttpStatusCode.BadGateway));
        var quiet = await f.RunWith("", false, "-z", "Unattended", "--yes", "--json");
        Assert.NotEqual(0, quiet.Code);
        Assert.Equal("stored-model", Assert.Single(f.Requests).Options.Model);
        var interactive = await f.RunWith("Question\ny\n/quit\n", true, "chat");
        Assert.Equal(0, interactive.Code);
        Assert.Contains("Second route", interactive.Out);
        Assert.Contains("fallback.example", interactive.Error);
        Assert.Equal(["stored-model", "stored-model", "standby"], f.Requests.Select(r => r.Options.Model));
        await f.Ok("config", "unset", "fallbacks");
        Assert.Null(f.Profile.Load().Fallbacks);
    }

    [Fact]
    public async Task ToolSearchFollowsPermissionSettings()
    {
        using var f = new CliFixture();
        await f.Ok("config", "set", "tool-search", "true");
        Assert.True(f.Profile.Load().ToolSearch);
        var tools = (await f.Ok("tools", "--json")).Json;
        Assert.Contains(tools.EnumerateArray(), t => t.GetProperty("name").GetString() == "tool_search");
        Assert.DoesNotContain(tools.EnumerateArray(), t => t.GetProperty("name").GetString() == "kanban_create");
        await f.Ok("config", "set", "disabled-toolsets", "board");
        tools = (await f.Ok("tools", "--json")).Json;
        Assert.DoesNotContain(tools.EnumerateArray(), t => t.GetProperty("name").GetString() == "tool_search");
    }

    [Fact]
    public async Task SessionsLabelSharedHistoryAndRequireAnExplicitPrivateBranchToReply()
    {
        using var f = new CliFixture();
        using var store = new SessionStore(f.Profile.SessionsPath, f.Profile.Name);
        var original = store.Create("Webhook", apiManaged: true);
        store.Append(original.Id, new("user", "Shared prompt"));
        Assert.Contains("[API] Webhook", (await f.Ok("sessions", "list")).Out);
        var sessions = (await f.Ok("sessions", "list", "--json")).Json;
        Assert.True(sessions.EnumerateArray().Single().GetProperty("apiManaged").GetBoolean());
        var denied = await f.RunWith("", false, "-z", "Personal note", "--resume", original.Id);
        Assert.NotEqual(0, denied.Code);
        Assert.Contains("sessions branch", denied.Error);
        Assert.Empty(f.Requests);
        var id = (await f.Ok("sessions", "branch", original.Id, "--json")).Json.GetProperty("id").GetString()!;
        Assert.False(store.Get(id)!.ApiManaged);
        Assert.NotEqual(0, (await f.Run("-z", "Unconfirmed", "--resume", id)).Code);
        Assert.Empty(f.Requests);
        await f.Ok("sessions", "model", id, "--model", f.Profile.Load().Model, "--yes");
        await f.Ok("-z", "Personal note", "--resume", id);
        Assert.Single(f.Requests);
        Assert.Equal("Shared prompt", Assert.Single(store.Messages(original.Id)).Content);
        Assert.Contains(store.Messages(id), m => m.Content == "Personal note");
    }
}
