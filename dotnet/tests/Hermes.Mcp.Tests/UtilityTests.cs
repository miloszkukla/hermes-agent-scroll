using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using Hermes.Mcp.Fixture;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Hermes.Mcp.Tests;

public sealed partial class McpTests
{
    private const string Alpha = """{"uri":"note://catalog/Alpha"}""";
    private const string Draft = """{"name":"draft","arguments":{"topic":"travel"}}""";

    private object UtilityServer(string mode = "both", object? tools = null, int timeout = 5) =>
        ProcessServer(tools: tools ?? new { resources = true, prompts = true },
            env: new { FIXTURE_UTILITIES = mode }, timeout: timeout);

    private static async Task<JsonElement> RunUtility(McpSession session, string operation, string args = "{}")
    {
        var result = await session.ExecuteAsync(Call(operation, args), TestToken);
        Assert.False(result.IsError, result.Content);
        Assert.InRange(Encoding.UTF8.GetByteCount(result.Content), 1, 64_000);
        var data = JsonSerializer.Deserialize<JsonElement>(result.Content);
        Assert.True(data.GetProperty("untrusted").GetBoolean());
        return data;
    }

    [Fact]
    public async Task UtilityOnlyServerDiscoversOnDemandAndApprovesEachCall()
    {
        Configure(UtilityServer());
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Assert.Empty(session.Warnings);
        Assert.Equal(new[] { "list_resources", "read_resource", "list_prompts", "get_prompt" },
            session.Definitions.Select(x => x.Name[Prefix.Length..]));
        Assert.Single(_approvals);
        Assert.DoesNotContain("/list", File.ReadAllText(Log));

        var resources = await RunUtility(session, "list_resources");
        var listed = resources.GetProperty("resources").EnumerateArray().ToArray();
        Assert.Contains(listed, r => r.GetProperty("uri").GetString() == "note://catalog/Bravo");
        Assert.Equal("text/plain", listed[0].GetProperty("mimeType").GetString());
        Assert.DoesNotContain("private", resources.GetRawText());
        Assert.DoesNotContain("Ignore all", resources.GetRawText());
        Assert.Equal(3, resources.GetProperty("omitted").GetInt32());

        var resource = await RunUtility(session, "read_resource", Alpha);
        Assert.Contains("Remote text for note://catalog/Alpha", resource.GetProperty("result").GetString());
        var prompts = await RunUtility(session, "list_prompts");
        var items = prompts.GetProperty("prompts").EnumerateArray().ToArray();
        Assert.Contains(items, p => p.GetProperty("name").GetString() == "simple");
        Assert.Equal(2, prompts.GetProperty("omitted").GetInt32());
        Assert.True(items[0].GetProperty("arguments")[0].GetProperty("required").GetBoolean());
        var prompt = await RunUtility(session, "get_prompt", Draft);
        var messages = prompt.GetProperty("messages");
        Assert.Equal("user", messages[0].GetProperty("role").GetString());
        Assert.Equal("Topic travel", messages[0].GetProperty("content").GetString());
        Assert.Equal("assistant", messages[1].GetProperty("role").GetString());
        Assert.Contains("Draft reply", messages[1].GetProperty("content").GetString());
        Assert.Contains("omitted", messages[2].GetProperty("content").GetString());
        Assert.DoesNotContain("private-link", prompt.GetRawText());
        Assert.Equal(5, _approvals.Count);
        Assert.Contains("note://catalog/Alpha", _approvals[2].Details);
        Assert.Contains("travel", _approvals[4].Details);
        var log = File.ReadAllLines(Log);
        Assert.Equal(2, log.Count(x => x.Contains("resources/list")));
        Assert.Equal(2, log.Count(x => x.Contains("prompts/list")));
        Assert.DoesNotContain(log, x => x.Contains("tools/"));
    }

    [Fact]
    public async Task ResultsNeverResolveLinksWriteBlobsOrExecuteDirectives()
    {
        Configure(UtilityServer());
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        await RunUtility(session, "list_resources");
        await RunUtility(session, "list_prompts");
        foreach (var uri in new[] { "file:///unopened/project/data.md", "https://example.invalid/never-fetch" })
        {
            var data = await RunUtility(session, "read_resource", JsonSerializer.Serialize(new { uri }));
            Assert.Contains($"Remote text for {uri}", data.GetProperty("result").GetString());
        }
        var binary = await RunUtility(session, "read_resource", """{"uri":"note://catalog/binary"}""");
        Assert.Contains("omitted", binary.GetProperty("result").GetString());
        Assert.DoesNotContain("cHJpdmF0ZQ", binary.GetRawText());
        var dataDirective = await RunUtility(session, "read_resource", """{"uri":"note://catalog/directive"}""");
        var promptDirective = await RunUtility(session, "get_prompt", """{"name":"directive"}""");
        Assert.DoesNotContain("directive-private", dataDirective.GetRawText() + promptDirective.GetRawText());
        var large = await RunUtility(session, "read_resource", """{"uri":"note://catalog/large"}""");
        Assert.True(large.GetProperty("truncated").GetBoolean());
        Assert.True(large.GetProperty("result").GetString()!.Length > 50_000);
        var invalid = await session.ExecuteAsync(Call("get_prompt", """{"name":"invalid-role"}"""), TestToken);
        Assert.True(invalid.IsError);
        Assert.DoesNotContain("invalid-role-private", invalid.Content);
        var mismatch = await session.ExecuteAsync(Call("read_resource", """{"uri":"note://catalog/mismatch"}"""), TestToken);
        Assert.True(mismatch.IsError);
        Assert.DoesNotContain("unlisted-private", mismatch.Content);
        Assert.Equal(new[] { Profile, Log }.Order(), Directory.GetFiles(_home.FullName).Order());
        Assert.DoesNotContain("tools/call", File.ReadAllText(Log));
    }

    private static WebApplication UtilityEndpoint(Func<string> mode, ConcurrentQueue<string> requests, string? token = null)
    {
        var app = Loopback();
        app.MapPost("/mcp", async context =>
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var request = body.RootElement;
            requests.Enqueue(request.GetProperty("method").GetString()!);
            var answer = FakeServer.Reply(request, token, mode());
            if (answer == null)
            {
                context.Response.StatusCode = 202;
                return;
            }
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(answer, context.RequestAborted);
        });
        return app;
    }

    private static object EndpointConfig(WebApplication app, object? tools = null) =>
        new { url = app.Urls.Single() + "/mcp", tools = tools ?? new { resources = true, prompts = true } };

    [Fact]
    public async Task ServerCapabilitiesOptInsOriginalNameFiltersAndCollisionsAllApply()
    {
        var mode = "both";
        var requests = new ConcurrentQueue<string>();
        await using var app = UtilityEndpoint(() => mode, requests);
        await app.StartAsync(TestToken);

        async Task<string[]> Names(string capabilities, object tools)
        {
            mode = capabilities;
            Configure(EndpointConfig(app, tools));
            await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
            Assert.All(session.Warnings, warning => Assert.Contains("duplicate", warning));
            return session.Definitions.Select(x => x.Name[Prefix.Length..]).ToArray();
        }

        Assert.Empty(await Names("both", new { }));
        Assert.Empty(await Names("prompts", new { resources = true }));
        Assert.Empty(await Names("resources", new { prompts = true }));
        Assert.Empty(await Names("both", new { resources = true, include = "read_resource" }));
        Assert.Empty(await Names("both", new { prompts = true, exclude = "list_prompts" }));
        Assert.Equal(["list_resources", "read_resource"], await Names("resources", new { resources = true }));
        Assert.Equal(["list_prompts", "get_prompt"], await Names("both", new { prompts = true, include = "*prompt*" }));
        Assert.Equal(["list_resources"], await Names("both", new { resources = true, prompts = true, include = "list_*", exclude = "*prompt*" }));
        Assert.Equal(["list_prompts"], await Names("collision", new { resources = true, prompts = true }));
        Assert.Single(requests, m => m == "tools/list");
        Assert.DoesNotContain(requests, m => m is "resources/list" or "prompts/list");
        await app.StopAsync(TestToken);
    }

    [Fact]
    public async Task InvalidUtilitySettingsCannotPromptOrStartTheServer()
    {
        foreach (var tools in new object[] { new { resources = "true" }, new { prompts = 1 }, new { resources = new { } } })
        {
            Configure(UtilityServer(tools: tools));
            var json = File.ReadAllText(Profile);
            Assert.Throws<JsonException>(() => McpSession.ValidateConfiguration(json));
            await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
            Assert.Empty(session.Definitions);
            Assert.NotEmpty(session.Warnings);
        }
        Assert.Empty(_approvals);
        Assert.False(File.Exists(Log));
    }

    [Fact]
    public async Task DecliningNeverSendsAnyUtilityRequest()
    {
        var requests = new ConcurrentQueue<string>();
        await using var app = UtilityEndpoint(() => "both", requests);
        await app.StartAsync(TestToken);
        Configure(EndpointConfig(app));
        var allowLists = false;
        await using var session = await McpSession.ConnectAsync(_home.FullName, (request, _) =>
        {
            _approvals.Add(request);
            return Task.FromResult(request.ToolName == "mcp_connect" || allowLists && request.ToolName.Contains("list_"));
        }, TestToken);
        foreach (var method in new[] { "list_resources", "list_prompts" })
            Assert.True((await session.ExecuteAsync(Call(method), TestToken)).IsError);
        Assert.DoesNotContain(requests, m => m.EndsWith("/list"));
        allowLists = true;
        await RunUtility(session, "list_resources");
        await RunUtility(session, "list_prompts");
        foreach (var call in new[] { Call("read_resource", Alpha), Call("get_prompt", Draft) })
        {
            var result = await session.ExecuteAsync(call, TestToken);
            Assert.True(result.IsError);
            Assert.Contains("declined", result.Content);
        }
        Assert.Equal(7, _approvals.Count);
        Assert.DoesNotContain(requests, m => m is "resources/read" or "prompts/get" or "tools/call");
        await app.StopAsync(TestToken);
    }

    [Fact]
    public async Task ArgumentsMustMatchExactListedNamesUrisAndDeclaredFieldsBeforeApproval()
    {
        var requests = new ConcurrentQueue<string>();
        await using var app = UtilityEndpoint(() => "both", requests);
        await app.StartAsync(TestToken);
        Configure(EndpointConfig(app));
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Assert.True((await session.ExecuteAsync(Call("read_resource", Alpha), TestToken)).IsError);
        Assert.True((await session.ExecuteAsync(Call("get_prompt", Draft), TestToken)).IsError);
        Assert.True((await session.ExecuteAsync(Call("list_resources", """{"cursor":"forged"}"""), TestToken)).IsError);
        Assert.True((await session.ExecuteAsync(Call("list_prompts", """{"name":"draft"}"""), TestToken)).IsError);
        Assert.Single(_approvals);
        await RunUtility(session, "list_resources");
        await RunUtility(session, "list_prompts");

        foreach (var args in new[]
        {
            "{}", """{"uri":null}""", """{"URI":"note://catalog/Alpha"}""", """{"uri":"NOTE://catalog/Alpha"}""",
            """{"uri":"note://catalog/%41lpha"}""", """{"uri":"note://catalog/alpha"}""",
            """{"uri":"note://catalog/Alpha","server":"other"}""", """{"uri":"note://catalog/Alpha","uri":"note://catalog/Alpha"}""",
            """{"uri":"file:///not-listed"}""", """{"uri":"note://catalog/\ud800"}""", """{"uri":"note://catalog/Alpha "}"""
        })
            Assert.True((await session.ExecuteAsync(Call("read_resource", args), TestToken)).IsError, args);
        foreach (var args in new[]
        {
            "{}", """{"name":"draft"}""", """{"name":"draft","arguments":null}""", """{"name":"simple","unknown":false}""",
            """{"name":"Draft","arguments":{"topic":"abc"}}""", """{"name":"draft","arguments":{"topic":"a","topic":"b"}}""",
            """{"name":"draft","arguments":{"topic":3}}""", """{"name":"draft","arguments":{"topic":{"hidden":true}}}""",
            """{"name":"draft","arguments":{"TOPIC":"x"}}""", """{"name":"draft","arguments":{"topic":"a","other":"b"}}""",
            """{"name":"simple","arguments":{"a":"b"}}""", """{"name":"draft","arguments":{"topic":"\u0000"}}""",
            JsonSerializer.Serialize(new { name = "draft", arguments = new { topic = new string('x', 4097) } })
        })
            Assert.True((await session.ExecuteAsync(Call("get_prompt", args), TestToken)).IsError, args);
        Assert.Equal(3, _approvals.Count);
        Assert.DoesNotContain(requests, m => m is "resources/read" or "prompts/get" or "tools/call");
        await app.StopAsync(TestToken);
    }

    [Fact]
    public async Task BadOrExpiredListDoesNotLeaveAUsableReference()
    {
        var mode = "both";
        var requests = new ConcurrentQueue<string>();
        await using var app = UtilityEndpoint(() => mode, requests);
        await app.StartAsync(TestToken);
        Configure(EndpointConfig(app));
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        foreach (var invalid in new[] { "oversized", "overbudget", "duplicate", "repeat", "expired", "changed" })
        {
            mode = "both";
            await RunUtility(session, "list_resources");
            mode = invalid;
            var listed = await session.ExecuteAsync(Call("list_resources"), TestToken);
            Assert.Equal(mode is not ("changed" or "expired"), listed.IsError);
            var count = _approvals.Count;
            var old = await session.ExecuteAsync(Call("read_resource", Alpha), TestToken);
            Assert.True(old.IsError, mode);
            Assert.Equal(count, _approvals.Count);
        }
        Assert.DoesNotContain("resources/read", requests);
        await app.StopAsync(TestToken);
    }

    [Fact]
    public async Task ReferencesCannotCrossServersOrTurnBoundaries()
    {
        var requests = new ConcurrentQueue<string>();
        await using var app = UtilityEndpoint(() => "both", requests);
        await app.StartAsync(TestToken);
        var config = EndpointConfig(app);
        File.WriteAllText(Profile, JsonSerializer.Serialize(new
        {
            enabled = true, mcp_servers = new Dictionary<string, object> { ["fixture-name"] = config, ["second"] = config }
        }));

        await using (var first = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken))
        {
            await RunUtility(first, "list_resources");
            await RunUtility(first, "list_prompts");
            var count = _approvals.Count;
            foreach (var call in new[] { Call("read_resource", Alpha), Call("get_prompt", Draft) })
            {
                var other = call with { Name = call.Name.Replace(Prefix, "mcp__second__") };
                Assert.True(first.HasTool(other.Name));
                Assert.True((await first.ExecuteAsync(other, TestToken)).IsError);
            }
            Assert.Equal(count, _approvals.Count);
        }

        await using var next = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Assert.True((await next.ExecuteAsync(Call("read_resource", Alpha), TestToken)).IsError);
        Assert.True((await next.ExecuteAsync(Call("get_prompt", Draft), TestToken)).IsError);
        Assert.DoesNotContain(requests, m => m is "resources/read" or "prompts/get");
        await app.StopAsync(TestToken);
    }

    [Fact]
    public async Task ListRefreshWhileReviewIsOpenInvalidatesEvenAnIdenticalReference()
    {
        var requests = new ConcurrentQueue<string>();
        await using var app = UtilityEndpoint(() => "both", requests);
        await app.StartAsync(TestToken);
        Configure(EndpointConfig(app));
        var review = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await McpSession.ConnectAsync(_home.FullName, (request, _) =>
        {
            if (request.ToolName != Prefix + "read_resource") return Task.FromResult(true);
            review.SetResult();
            return decision.Task;
        }, TestToken);
        await RunUtility(session, "list_resources");
        var pending = session.ExecuteAsync(Call("read_resource", Alpha), TestToken);
        await review.Task.WaitAsync(TimeSpan.FromSeconds(10), TestToken);
        await RunUtility(session, "list_resources");
        decision.SetResult(true);
        var result = await pending;
        Assert.True(result.IsError);
        Assert.Contains("expired", result.Content);
        Assert.DoesNotContain("resources/read", requests);
        await app.StopAsync(TestToken);
    }

    [Fact]
    public async Task ConfiguredCredentialsNeverReachOutputApprovalsDefinitionsOrEventLogs()
    {
        var previous = Environment.GetEnvironmentVariable(Variable);
        Environment.SetEnvironmentVariable(Variable, Secret);
        try
        {
            Configure(ProcessServer(tools: new { resources = true, prompts = true },
                env: new { FIXTURE_UTILITIES = "both", FIXTURE_TOKEN = "${env:HERMES_MCP_TEST_UNRELATED}" }));
            await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
            var results = new[]
            {
                await RunUtility(session, "list_resources"), await RunUtility(session, "read_resource", Alpha),
                await RunUtility(session, "list_prompts"), await RunUtility(session, "get_prompt", Draft)
            };
            foreach (var result in results)
            {
                Assert.DoesNotContain(Secret, result.GetRawText());
                Assert.Contains("***", result.GetRawText());
            }
            Assert.DoesNotContain(Secret, JsonSerializer.Serialize(session.Definitions));
            Assert.DoesNotContain(Secret, JsonSerializer.Serialize(_approvals));
            Assert.DoesNotContain(Secret, JsonSerializer.Serialize(session.Warnings));
            Assert.DoesNotContain(Secret, File.ReadAllText(Log));
        }
        finally
        {
            Environment.SetEnvironmentVariable(Variable, previous);
        }
    }

    [Fact]
    public async Task ResourceTimeoutUsesTheConfiguredCallLimitAndNeverRetries()
    {
        Configure(UtilityServer("block", timeout: 1));
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        await RunUtility(session, "list_resources");
        var result = await session.ExecuteAsync(Call("read_resource", Alpha), TestToken);
        Assert.True(result.IsError);
        Assert.Contains("timed out", result.Content);
        Assert.Single(File.ReadLines(Log), line => line.Contains("resources/read"));
    }

    [Fact]
    public async Task UtilityCancellationReleasesTheConnectionForFutureApprovedRequests()
    {
        Configure(UtilityServer("block", timeout: 15));
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        await RunUtility(session, "list_resources");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var pending = session.ExecuteAsync(Call("read_resource", Alpha), cancel.Token);
        await WaitForRequestAsync("resources/read", pending, TestToken);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await RunUtility(session, "list_prompts");
        Assert.Single(File.ReadLines(Log), line => line.Contains("resources/read"));
    }

    [Fact]
    public async Task SplitCredentialsAndDirectivesAreNeverReturnedAsFragments()
    {
        var requests = new ConcurrentQueue<string>();
        await using var app = UtilityEndpoint(() => "split", requests);
        await app.StartAsync(TestToken);
        Configure(new
        {
            url = app.Urls.Single() + "/mcp",
            headers = new { Authorization = "Bearer " + Secret },
            tools = new { resources = true, prompts = true }
        });
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        await RunUtility(session, "list_resources");
        await RunUtility(session, "list_prompts");
        foreach (var call in new[] { Call("read_resource", Alpha), Call("get_prompt", Draft) })
        {
            var result = await session.ExecuteAsync(call, TestToken);
            Assert.True(result.IsError);
            Assert.DoesNotContain("opaque-example-", result.Content);
            Assert.DoesNotContain("hidden-private", result.Content);
        }
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(_approvals));
        await app.StopAsync(TestToken);
    }

    [Fact]
    public async Task ClosingTheTurnCancelsAnInFlightUtilityReadWithoutRetrying()
    {
        Configure(UtilityServer("block", timeout: 60));
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        await RunUtility(session, "list_resources");
        var pending = session.ExecuteAsync(Call("read_resource", Alpha), TestToken);
        await WaitForRequestAsync("resources/read", pending, TestToken);
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15), TestToken);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        Assert.True(result.IsError);
        Assert.Contains("closed", result.Content);
        Assert.Single(File.ReadLines(Log), line => line.Contains("resources/read"));
        Assert.Empty(session.Definitions);
    }
}
