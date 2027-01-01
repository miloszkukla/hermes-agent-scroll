using System.Net;
using System.Net.Sockets;
using Hermes.Application;
using Hermes.Messaging;

namespace Hermes.Cli.Tests;

public sealed class ServiceTests
{
    [Fact]
    public async Task IsolatedRoutesCannotReadOtherChatsOrInheritLocalInstructions()
    {
        using var f = new CliFixture();
        var router = new MessagingConversations(f.Profile.Home, f.Profile.Load(), f.CreateProvider);
        var first = new IncomingMessage("telegram", "11", "42", "73", null, "01", "first", true, false);
        var other = first with { SenderId = "44", Text = "second" };
        string id = await router.CreateAsync(first, f.Token);
        Assert.Equal("Hello λ", await router.RespondAsync(id, first, f.Token));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => router.RespondAsync(id, other, f.Token));
        string otherId = await router.CreateAsync(other, f.Token);
        await router.RespondAsync(otherId, other, f.Token);
        Assert.NotEqual(id, otherId);
        var usage = await router.UsageAsync(id, first, f.Token);
        Assert.Equal(13, usage.InputTokens);
        Assert.Equal(5, usage.OutputTokens);
        Assert.Equal(2, usage.CachedTokens);
        Assert.Equal(1, usage.Requests);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => router.UsageAsync(id, other, f.Token));
        Assert.All(f.Requests, request =>
        {
            Assert.Empty(request.Tools);
            Assert.DoesNotContain("profile-private", request.Messages.First().Content);
            Assert.Single(request.Messages, m => m.Role == "user");
        });
        Assert.Equal(["default"], f.Profile.Names());
        Assert.False(File.Exists(f.Profile.SessionsPath));
        Assert.True(File.Exists(Path.Combine(f.Profile.Home, "messaging", "profiles", first.ScopeId, "conversations.db")));
    }

    [Fact]
    public void DelegatedWorkspaceAccessRequiresExplicitServerSelection()
    {
        Assert.False(Arguments.Parse(["serve", "--workspace", "folder"]).Has("allow-delegation"));
        Assert.True(Arguments.Parse(["serve", "--workspace", "folder", "--allow-delegation"]).Has("allow-delegation"));
        Assert.True(Arguments.Parse(["gateway", "run", "--allow-delegation", "--workspace", "folder"]).Has("allow-delegation"));
        Assert.Throws<ArgumentException>(() => Arguments.Parse(["serve", "--allow-delegation"]));
        Assert.Throws<ArgumentException>(() => Arguments.Parse(["gateway", "run", "--allow-delegation"]));
        Assert.Throws<ArgumentException>(() => Arguments.Parse(["gateway", "chat", "--workspace", "folder", "--allow-delegation"]));
        Assert.Throws<ArgumentException>(() => Arguments.Parse(["ask", "--workspace", "folder", "--allow-delegation"]));
    }

    [Theory]
    [InlineData("--webhooks")]
    [InlineData("--a2a")]
    public void RouteConfigurationAppliesOnlyToServerCommands(string option)
    {
        Assert.Equal("routes.json", Arguments.Parse(["serve", option, "routes.json"]).Get(option[2..]));
        Assert.Equal("routes.json", Arguments.Parse(["gateway", "run", option, "routes.json"]).Get(option[2..]));
        Assert.Throws<ArgumentException>(() => Arguments.Parse(["gateway", "chat", option, "routes.json"]));
        Assert.Throws<ArgumentException>(() => Arguments.Parse(["-z", "hello", option, "routes.json"]));
    }

    [Theory]
    [InlineData("serve", "--webhooks", "webhook")]
    [InlineData("gateway", "--webhooks", "webhook")]
    [InlineData("serve", "--a2a", "A2A")]
    [InlineData("gateway", "--a2a", "A2A")]
    public async Task ServerCommandsValidateRouteFilesBeforeListening(string command, string option, string expected)
    {
        using var f = new CliFixture();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        string path = Path.Combine(f.Workspace, "routes.json");
        await File.WriteAllTextAsync(path, "{", f.Token);
        using var error = new StringWriter();
        string[] words = command == "serve" ? ["serve"] : ["gateway", "run"];
        int result = await f.App(TextReader.Null, TextWriter.Null, error).RunAsync(
            ["--home", f.Root, .. words, "--workspace", f.Workspace, option, path], timeout.Token);
        Assert.Equal(2, result);
        Assert.Contains(expected, error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(f.ApiKey, error.ToString());
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("lab")]
    [InlineData("default,default")]
    [InlineData("default,missing")]
    [InlineData("default,../unsafe")]
    public async Task GroupOptInValidatesMembershipBeforeServing(string names)
    {
        using var f = new CliFixture();
        var result = await f.Run("serve", "--group-profiles", names);
        Assert.Equal(2, result.Code);
        Assert.Contains("two to six", result.Error);
    }

    [Fact]
    public async Task AttachRequiresJsonAndRejectsOffHostOriginWithoutReturningSecrets()
    {
        using var f = new CliFixture();
        Assert.Equal(2, (await f.Run("gateway", "attach")).Code);
        var blocked = await f.Run("gateway", "attach", "--json", "--recover", "--origin", "https://example.test");
        Assert.Equal(1, blocked.Code);
        Assert.Equal("not_ready", blocked.Json.GetProperty("reason_code").GetString());
        Assert.DoesNotContain(f.ApiKey, blocked.Error + blocked.Out);
    }

    [Fact]
    public void BackgroundJobsRequireAnExplicitServerWorkspaceAndIndependentOptIn()
    {
        Assert.False(Arguments.Parse(["serve", "--workspace", "folder", "--allow-delegation"]).Has("allow-background"));
        Assert.True(Arguments.Parse(["serve", "--workspace", "folder", "--allow-background"]).Has("allow-background"));
        Assert.True(Arguments.Parse(["gateway", "run", "--allow-background", "--workspace", "folder"]).Has("allow-background"));
        Assert.Throws<ArgumentException>(() => Arguments.Parse(["serve", "--allow-background"]));
        Assert.Throws<ArgumentException>(() => Arguments.Parse(["gateway", "run", "--allow-background"]));
        Assert.Throws<ArgumentException>(() => Arguments.Parse(["gateway", "chat", "--workspace", "folder", "--allow-background"]));
        Assert.Throws<ArgumentException>(() => Arguments.Parse(["ask", "--workspace", "folder", "--allow-background"]));
    }

    [Fact]
    public async Task LocalServerIssuesGrantAndStreamsThroughTheNativeGateway()
    {
        using var f = new CliFixture();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(45));
        using var errors = new StringWriter();
        var server = f.App(TextReader.Null, TextWriter.Null, errors).RunAsync(
            ["--home", f.Root, "serve", "--port", port.ToString(), "--model", "server-model"], lifetime.Token);
        try
        {
            string origin = "http://127.0.0.1:" + port;
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            while (!server.IsCompleted)
            {
                try
                {
                    using var response = await client.GetAsync(origin + "/health", lifetime.Token);
                    if (response.IsSuccessStatusCode)
                        break;
                }
                catch (HttpRequestException) { }
                await Task.Delay(50, lifetime.Token);
            }
            Assert.False(server.IsCompleted, errors.ToString());
            var grant = await f.Ok("gateway", "attach", "--start", "--json", "--origin", origin);
            Assert.NotEmpty(grant.Json.GetProperty("ticket").GetString()!);
            Assert.DoesNotContain(f.ApiKey, grant.Out);
            var pinned = await f.Ok("-p", "api", "gateway", "attach", "--json", "--origin", origin);
            Assert.Equal("api", pinned.Json.GetProperty("endpoint").GetProperty("profile_name").GetString());
            var wrong = await f.Run("-p", "default", "gateway", "attach", "--json", "--origin", origin);
            Assert.Equal(1, wrong.Code);
            Assert.Equal("not_ready", wrong.Json.GetProperty("reason_code").GetString());
            Assert.DoesNotContain("ticket", wrong.Out + wrong.Error);
            Assert.DoesNotContain(f.ApiKey, wrong.Out + wrong.Error);
            var reply = await f.Ok("gateway", "chat", "--origin", origin, "-z", "hello", "--json", "--run-budget", "15");
            Assert.Equal("Hello λ", reply.Json.GetProperty("text").GetString());
            Assert.DoesNotContain(f.ApiKey, reply.Out + reply.Error);
            Assert.Equal("server-model", Assert.Single(f.Requests).Options.Model);
            Assert.Empty(f.Requests.Single().Tools);
            var rows = await f.Ok("gateway", "list", "--origin", origin, "--json");
            Assert.Equal(reply.Json.GetProperty("session_id").GetString(), rows.Json[0].GetProperty("id").GetString());
            string id = reply.Json.GetProperty("session_id").GetString()!;
            var context = await f.Ok("gateway", "context", id, "--json", "--origin", origin);
            Assert.True(context.Json.GetProperty("hasBudgetDetails").GetBoolean());
            Assert.True(context.Json.GetProperty("contextUsed").GetInt32() > 0);
            Assert.DoesNotContain("hello", context.Out);
            Assert.DoesNotContain(f.ApiKey, context.Out);
            var inbox = await f.Ok("gateway", "inbox", "--origin", origin, "--json");
            Assert.Empty(inbox.Json.GetProperty("items").EnumerateArray());
            Assert.Equal(0, inbox.Json.GetProperty("unreadCount").GetInt32());
            Assert.Equal(1, (await f.Run("gateway", "read", id, "--origin", origin)).Code);
            var plan = await f.Ok("gateway", "todos", id, "--origin", origin, "--format", "json");
            Assert.Equal(id, plan.Json.GetProperty("sessionId").GetString());
            Assert.Empty(plan.Json.GetProperty("todos").EnumerateArray());
            Assert.Equal(0, plan.Json.GetProperty("revision").GetInt32());
            Assert.DoesNotContain("hello", plan.Out, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(f.ApiKey, plan.Out);
            var view = await f.RunWith("/context all\n/plan\n/activity\n/quit\n", true, "gateway", "chat", "--origin", origin, "-r", id);
            Assert.True(view.Code == 0, view.Error);
            Assert.Contains("Context estimate", view.Out);
            Assert.Contains("private local project chat", view.Error);
            Assert.Contains("no available plan", view.Out);
            Assert.Single(f.Requests);
            Assert.Equal(0, (await f.Ok("sessions", "list", "--json")).Json.GetArrayLength());
        }
        finally
        {
            await lifetime.CancelAsync();
            await server.WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        }
    }
}
