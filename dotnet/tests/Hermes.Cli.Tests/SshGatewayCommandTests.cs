using Hermes.Application;
using Hermes.Gateway.Tests;

namespace Hermes.Cli.Tests;

public sealed class SshGatewayCommandTests
{
    private static async Task<CliResult> RunAsync(CliFixture fixture, List<CliApplication.SshRoute> routes,
        TestGateway? server, string[] args, string input = "")
    {
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var app = new CliApplication(new StringReader(input), output, diagnostics, createProvider: fixture.CreateProvider)
        {
            GetApiKey = () => throw new InvalidOperationException("The native server credential is unrelated to SSH."),
            RemoteVariable = _ => throw new InvalidOperationException("Remote HTTP credentials are unrelated to SSH."),
            ConnectSsh = (client, route, token) =>
            {
                routes.Add(route);
                if (server == null)
                    throw new InvalidOperationException("An invalid command tried to open a connection.");
                return client.ConnectAsync(server.Endpoint, "ssh-unit-ticket", token);
            }
        };
        var code = await app.RunAsync(["--home", fixture.Root, .. args], fixture.Token);
        var result = new CliResult(code, output.ToString(), diagnostics.ToString());
        Assert.DoesNotContain("ssh-unit-ticket", result.Out + result.Error);
        Assert.DoesNotContain("profile-private", result.Out + result.Error);
        return result;
    }

    [Theory]
    [InlineData("inbox")]
    [InlineData("read")]
    [InlineData("unread")]
    [InlineData("plan")]
    [InlineData("controls")]
    public async Task GatewayActivityUsesTextWithoutLeakingTheHistoryOrOpeningALocalChat(string action)
    {
        using var f = new CliFixture();
        await using var server = await TestGateway.StartAsync();
        var routes = new List<CliApplication.SshRoute>();
        string[] fields = action == "inbox" ? ["--limit", "3"] : ["chat"];
        var command = RunAsync(f, routes, server, ["gateway", action, .. fields, "--ssh", "test@lab"]);
        var peer = await server.HandshakeAsync("ssh-unit-ticket").WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        string expected;
        if (action == "inbox")
        {
            var call = await peer.RequestAsync("inbox.list");
            Assert.Equal(3, call.Params.GetProperty("limit").GetInt32());
            await peer.ResultAsync(call, new
            {
                items = new[] { new { session_id = "chat", job_id = "build", job_name = "Nightly",
                    preview = "Build\nready", delivered_at = 3600, unread = true, running = true } },
                unread_count = 5
            });
            expected = "chat  Build ready";
        }
        else if (action is "plan" or "controls")
        {
            var call = await peer.RequestAsync("session.resume");
            Assert.True(call.Params.GetProperty("omit_messages").GetBoolean());
            Assert.Equal("chat", call.Params.GetProperty("session_id").GetString());
            await peer.ResultAsync(call, new
            {
                session_id = "chat", subscription_id = "sub", replay_epoch = "e", running = true,
                revision = 4, last_sequence = 1, execution_generation = 2,
                messages_omitted = true, message_count = 10000, info = new { title = "profile-private" },
                todo_state = new { revision = 2, todos = new[] { new { id = "build", status = "in_progress", content = "Build λ" } } }
            });
            expected = "[in_progress] build  Build λ";
            if (action == "controls")
            {
                var read = await peer.RequestAsync("session.control.read");
                Assert.Equal("chat", read.Params.GetProperty("session_id").GetString());
                await peer.ResultAsync(read, new
                {
                    control = new
                    {
                        revision = "r1", updated_at = 3600, goal = (object?)null, loop = (object?)null,
                        heartbeat = new { prompt = "Check on release", status = "active", interval_seconds = 600,
                            created_at = 1000, last_fired_at = 3000, fire_count = 2 }
                    }
                });
                expected = "Heartbeat · Active · Every 10m · 2 checks";
            }
        }
        else
        {
            var call = await peer.RequestAsync("inbox.read");
            Assert.Equal("chat", call.Params.GetProperty("session_id").GetString());
            Assert.Equal(action == "read", call.Params.GetProperty("read").GetBoolean());
            await peer.ResultAsync(call, new { session_id = "chat", unread = action == "unread" });
            expected = $"Marked chat as {action}.";
        }
        var result = await command.WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains(expected, result.Out);
        if (action == "inbox")
        {
            Assert.Contains("5 unread", result.Out);
            Assert.Contains("Nightly (running)", result.Out);
        }
        Assert.Single(routes);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task InteractivePlanReadsTheLatestLiveUpdateAndLeavesTodosForwardingAlone()
    {
        using var f = new CliFixture();
        await using var server = await TestGateway.StartAsync();
        var routes = new List<CliApplication.SshRoute>();
        var command = RunAsync(f, routes, server, ["gateway", "chat", "--ssh", "test@lab", "--interactive"],
            "/activity\n/todos\n/activity\n/quit\n");
        var peer = await server.HandshakeAsync("ssh-unit-ticket").WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        await peer.ReplySnapshotAsync(await peer.RequestAsync("session.create"));
        var submit = await peer.RequestAsync("prompt.submit");
        Assert.Equal("/todos", submit.Params.GetProperty("text").GetString());
        await peer.ResultAsync(submit, new
        {
            admission_id = "accepted", @ref = new { profile_id = "default", session_id = "chat" }, status = "queued"
        });
        await peer.EventAsync(new
        {
            type = "todo.updated", session_id = "chat", replay_epoch = "epoch", execution_generation = 1, seq = 1,
            payload = new { revision = 4, todos = new[] { new { id = "build", status = "completed", content = "Build λ" } } }
        });
        await peer.EventAsync(new
        {
            type = "message.complete", session_id = "chat", replay_epoch = "epoch", execution_generation = 1, seq = 2,
            admission_id = "accepted", payload = new { text = "Reply λ", status = "complete" }
        });
        var result = await command.WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("no available plan", result.Out);
        Assert.Contains("[completed] build  Build λ", result.Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task GatewayActivityFailsBeforeAnExplicitStartupOnInvalidRequests()
    {
        using var f = new CliFixture();
        var routes = new List<CliApplication.SshRoute>();
        string[][] cases =
        [
            ["inbox", "extra"], ["inbox", "--limit", "0"], ["inbox", "--limit", "201"], ["inbox", "--limit", "many"],
            ["read"], ["read", "a", "b"], ["read", "a\nb"], ["unread", " "], ["unread", "a", "--limit", "2"],
            ["todos", "a", "--format", "stream-json"], ["plan"], ["plan", "a", "--query", "bad"],
            ["agents"], ["agents", "a b"], ["agents", "a", "watch", "--json"], ["tasks", "a", "stop", "b", "c"],
            ["agents", "a", "steer", "b"], ["agents", "a", "steer", "b", new string('a', 4001)],
            ["agents", "a", "steer", "b", new string('界', 2731)], ["agents", "a", "pause"], ["agents", "a", "--all"]
        ];
        foreach (var args in cases)
            Assert.Equal(2, (await RunAsync(f, routes, null, ["gateway", .. args, "--ssh", "test@lab", "--start"])).Code);
        Assert.Empty(routes);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SshProfileAndStartupAreIndependentOfLocalPreferences(bool custom)
    {
        using var f = new CliFixture();
        var local = new Profile(f.Root, "mine");
        local.Save(f.Profile.Load() with { GatewayExecutable = Path.Combine(f.Root, "missing"), GatewayProfile = "saved" });
        var calls = new List<CliApplication.SshRoute>();
        await using var server = await TestGateway.StartAsync();
        string[] options = custom
            ? ["--gateway-profile", "Remote", "--remote-hermes", "~/bin/hermes", "--port", "2222", "--start"]
            : [];
        var command = RunAsync(f, calls, server, ["-p", "mine", "gateway", "status", "--ssh", "test@lab", "--json", .. options]);
        await server.HandshakeAsync("ssh-unit-ticket", "remote-id").WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        var result = await command;
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal("remote-id", result.Json.GetProperty("profileId").GetString());
        var expected = custom ? new CliApplication.SshRoute("test@lab", "Remote", 2222, "~/bin/hermes", true) :
            new CliApplication.SshRoute("test@lab", "default", null, "hermes", false);
        Assert.Equal(expected, Assert.Single(calls));
        Assert.Equal("saved", local.Load().GatewayProfile);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SshChatUsesTheOrdinaryGatewayProtocolAndAcceptsRedirectedInput(bool alias)
    {
        using var f = new CliFixture();
        var routes = new List<CliApplication.SshRoute>();
        await using var server = await TestGateway.StartAsync();
        string[] words = alias ? ["ask", "--gateway"] : ["gateway", "chat"];
        var command = RunAsync(f, routes, server, [.. words, "--ssh", "lab", "--model", "fixture", "--workspace",
            "/remote/project", "--json", "--run-budget", "15"], input: "Inspect this λ.");
        var peer = await server.HandshakeAsync("ssh-unit-ticket").WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        var create = await peer.RequestAsync("session.create");
        Assert.Equal("fixture", create.Params.GetProperty("model").GetString());
        Assert.Equal("/remote/project", create.Params.GetProperty("cwd").GetString());
        await peer.ReplySnapshotAsync(create);
        var submit = await peer.RequestAsync("prompt.submit");
        Assert.Equal("Inspect this λ.", submit.Params.GetProperty("text").GetString());
        await peer.ResultAsync(submit, new
        {
            admission_id = "accepted", @ref = new { profile_id = "default", session_id = "chat" }, status = "queued"
        });
        await peer.EventAsync(new
        {
            type = "message.complete", session_id = "chat", replay_epoch = "epoch", execution_generation = 1, seq = 1,
            admission_id = "accepted", payload = new { text = "Reply λ", status = "complete" }
        });
        var result = await command;
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal("Reply λ", result.Json.GetProperty("text").GetString());
        Assert.False(Assert.Single(routes).Start);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RejectsAmbiguityAndInvalidCommandsBeforeStartupOrConnection()
    {
        using var f = new CliFixture();
        var calls = new List<CliApplication.SshRoute>();
        string[][] invalid =
        [
            ["serve"], ["gateway", "run"], ["gateway", "attach", "--json"], ["gateway", "discover"],
            ["chat", "-z", "hello"], ["ask", "-z", "hello"], ["config", "show"],
            ["gateway", "list", "--origin", "http://127.0.0.1"], ["gateway", "list", "--remote", "https://example.test"],
            ["gateway", "list", "--executable", "hermes"], ["gateway", "list", "--recover"],
            ["gateway", "list", "--gateway-profile", "bad profile"], ["gateway", "list", "--port", "0"],
            ["gateway", "list", "--port", "65536"], ["gateway", "list", "--port", "abc"],
            ["gateway", "list", "--remote-hermes", "other --argument"], ["gateway", "list", "--remote-hermes", "./hermes"],
            ["gateway", "list", "--ssh", "second"], ["gateway", "status", "id"], ["gateway", "show"],
            ["gateway", "context", "id", "extra"], ["gateway", "history", "one", "two"],
            ["gateway", "list", "--format", "stream-json"], ["gateway", "list", "-z", "prompt"],
            ["gateway", "chat", "-z", "one", "two"], ["gateway", "chat", "-z", "x", "--run-budget", "0"],
            ["gateway", "chat", "-z", "x", "--provider", "custom"], ["gateway", "chat", "--yes", "-z", "x"],
            ["gateway", "chat", "--chat-only", "-z", "x"], ["gateway", "chat", "-r", "id", "--workspace", "foo"],
            ["gateway", "chat", "-c", "--model", "override"], ["gateway", "chat", "--skills", "guide"],
            ["gateway", "chat"], ["gateway", "chat", "--attach", f.Profile.SettingsPath]
        ];
        foreach (var args in invalid)
        {
            var result = await RunAsync(f, calls, null, [.. args, "--ssh", "lab", "--start"]);
            Assert.True(result.Code == 2, string.Join(" ", args) + " → " + result.Error);
        }
        foreach (string target in new[] { "", "lab:22", "ssh://example.test", "some user@lab", "-option" })
            Assert.Equal(2, (await RunAsync(f, calls, null, ["gateway", "status", "--ssh=" + target])).Code);
        Assert.Equal(2, (await RunAsync(f, calls, null, ["gateway", "list", "--remote-hermes", "hermes"])).Code);
        Assert.Empty(calls);
        Assert.Empty(f.Requests);
    }
}
