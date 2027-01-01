using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Hermes.Core;
using Hermes.Mcp.Fixture;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Hermes.Mcp.Tests;

public sealed partial class McpTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-mcp-");
    private readonly List<ApprovalRequest> _approvals = [];
    private const string Variable = "HERMES_MCP_TEST_UNRELATED";
    private const string Secret = "opaque-example-value";
    private const string Prefix = "mcp__fixture_name__";
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static string Dotnet => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!,
        "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
    private string Profile => Path.Combine(_home.FullName, "mcp.json");
    private string Log => Path.Combine(_home.FullName, "server events.jsonl");

    public void Dispose() => _home.Delete(true);

    private Task<bool> Approve(ApprovalRequest request, CancellationToken _)
    {
        _approvals.Add(request);
        return Task.FromResult(true);
    }

    private void Configure(object server, bool enabled = true)
    {
        var config = new { enabled, mcp_servers = new Dictionary<string, object> { ["fixture-name"] = server } };
        File.WriteAllText(Profile, JsonSerializer.Serialize(config));
    }

    private object ProcessServer(bool enabled = true, object? tools = null, int timeout = 5, object? env = null) => new
    {
        enabled,
        command = Dotnet,
        args = new[] { typeof(FakeServer).Assembly.Location, Log },
        cwd = _home.FullName,
        env = env ?? new { },
        timeout,
        tools = tools ?? new { }
    };

    private static ToolCall Call(string tool, string args = "{}") => new("id", Prefix + tool, args);

    private async Task WaitForRequestAsync(string method, Task pending, CancellationToken token)
    {
        while (!pending.IsCompleted)
        {
            if (File.Exists(Log))
            {
                using var log = new FileStream(Log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(log);
                if ((await reader.ReadToEndAsync(token)).Contains(method))
                    return;
            }
            await Task.Delay(25, token);
        }
        Assert.Fail("The server completed before the expected request.");
    }

    [Fact]
    public void ConfigurationValidationDoesNotReadCredentialsOrStartAProcess()
    {
        var config = new
        {
            enabled = true,
            mcp_servers = new
            {
                fixture = ProcessServer(env: new { FIXTURE_TOKEN = "${env:HERMES_MCP_NOT_SET}" }),
                other = new { url = "https://not-running.invalid/mcp", headers = new { Authorization = "Bearer $" + "{NOT_SET}" } }
            }
        };
        McpSession.ValidateConfiguration("{}");
        McpSession.ValidateConfiguration(JsonSerializer.Serialize(config));
        Assert.False(File.Exists(Log));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("""{"enabled":true,"enabled":false}""")]
    [InlineData("""{"mcp_servers":{"a":{}}}""")]
    [InlineData("""{"mcp_servers":{"a":{"command":"dotnet","timeout":0}}}""")]
    [InlineData("""{"mcp_servers":{"space name":{"command":"dotnet"}}}""")]
    [InlineData("""{"mcp_servers":{"a":{"command":"dotnet","tools":{"include":[false]}}}}""")]
    [InlineData("""{"mcp_servers":{"a":{"url":"https://example.org","headers":{"X-Key":"a","x-key":"b"}}}}""")]
    [InlineData("""{"mcp_servers":{"a":{"url":"https://example.org","headers":{"X-Key":"${bad variable}"}}}}""")]
    [InlineData("""{"mcp_servers":{"a":{"url":"http://example.org"}}}""")]
    public void DesktopConfigurationValidationRejectsInvalidSettings(string json)
    {
        var failure = Record.Exception(() => McpSession.ValidateConfiguration(json));
        Assert.True(failure is InvalidDataException or JsonException, failure?.ToString());
    }

    [Fact]
    public void ConfigurationValidationCountsUtf8Bytes()
    {
        var json = JsonSerializer.Serialize(new { mcp_servers = new { demo = new { command = "dotnet", args = new[] { "placeholder" } } } });
        Assert.Throws<InvalidDataException>(() => McpSession.ValidateConfiguration(json.Replace("placeholder", new string('文', 90_000))));
    }

    [Fact]
    public async Task DisabledOrUnattendedProfilesNeverStartAServer()
    {
        await using var missing = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Configure(ProcessServer(), enabled: false);
        await using var disabled = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Configure(ProcessServer(enabled: false));
        await using var skipped = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Configure(ProcessServer());
        await using var unattended = await McpSession.ConnectAsync(_home.FullName, null, TestToken);

        Assert.All(new[] { missing, disabled, skipped, unattended }, session =>
        {
            Assert.Empty(session.Definitions);
            Assert.Empty(session.Warnings);
        });
        Assert.Empty(_approvals);
        Assert.False(File.Exists(Log));
    }

    [Fact]
    public async Task StartupDenialPreventsLaunchingTheExecutable()
    {
        Configure(ProcessServer());
        await using var denied = await McpSession.ConnectAsync(_home.FullName, (request, _) =>
        {
            _approvals.Add(request);
            return Task.FromResult(false);
        }, TestToken);

        var request = Assert.Single(_approvals);
        Assert.Equal("mcp_connect", request.ToolName);
        Assert.Contains("Hermes.Mcp.Fixture.dll", request.Details);
        Assert.Contains("declined", Assert.Single(denied.Warnings));
        Assert.False(File.Exists(Log));
        Assert.Empty(denied.Definitions);
    }

    [Fact]
    public async Task CancellingApprovalPropagatesEvenIfThePromptReturnsFalse()
    {
        Configure(ProcessServer());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            McpSession.ConnectAsync(_home.FullName, (_, _) =>
            {
                cts.Cancel();
                return Task.FromResult(false);
            }, cts.Token));
        Assert.False(File.Exists(Log));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{bad-json")]
    [InlineData("""{"enabled":true,"enabled":false}""")]
    [InlineData("""{"enabled":true,"mcp_servers":{"a":null}}""")]
    [InlineData("""{"enabled":true,"mcp_servers":{"a":{"command":"dotnet","typo":1}}}""")]
    public async Task MalformedProfileFailsClosed(string json)
    {
        File.WriteAllText(Profile, json);
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Assert.Contains("mcp.json", Assert.Single(session.Warnings));
        Assert.Empty(session.Definitions);
        Assert.Empty(_approvals);
    }

    [Theory]
    [InlineData("""{"url":"http://example.org/mcp"}""")]
    [InlineData("""{"url":"https://user:pass@example.org/mcp"}""")]
    [InlineData("""{"url":"https://example.org/mcp?token=hello"}""")]
    [InlineData("""{"url":"https://example.org/mcp","command":"dotnet"}""")]
    [InlineData("""{"url":"https://example.org/mcp","headers":{"Host":"example.org"}}""")]
    [InlineData("""{"command":"./unsafe"}""")]
    [InlineData("""{"command":"dotnet","cwd":"../folder"}""")]
    [InlineData("""{"command":"dotnet","args":["--token","secret"]}""")]
    [InlineData("""{"command":"dotnet","timeout":0}""")]
    public async Task InvalidServersNeverReachTheApprovalDialog(string json)
    {
        Configure(JsonSerializer.Deserialize<JsonElement>(json));
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Assert.Single(session.Warnings);
        Assert.Empty(_approvals);
        Assert.Empty(session.Definitions);
    }

    [Fact]
    public async Task OversizedOrLinkedProfilesAreIgnored()
    {
        Configure(ProcessServer());
        var target = Path.Combine(_home.FullName, "other.json");
        File.Move(Profile, target);
        File.WriteAllText(Profile, File.ReadAllText(target) + new string(' ', 262_144));
        await using var oversized = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Assert.Single(oversized.Warnings);
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(Profile);
            File.CreateSymbolicLink(Profile, target);
            await using var linked = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
            Assert.Single(linked.Warnings);
        }
        Assert.Empty(_approvals);
        Assert.False(File.Exists(Log));
    }

    [Fact]
    public async Task MissingVariableDoesNotStartAProcess()
    {
        var key = "HERMES_MCP_MISSING_" + Guid.NewGuid().ToString("N");
        Configure(ProcessServer(env: new { FIXTURE_TOKEN = "${" + key + "}" }));
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Assert.Contains(key, Assert.Single(session.Warnings));
        Assert.Single(_approvals);
        Assert.False(File.Exists(Log));
    }

    [Fact]
    public async Task StdioDiscoversAllPagesFiltersCollisionsAndCleansUp()
    {
        var previous = Environment.GetEnvironmentVariable(Variable);
        Environment.SetEnvironmentVariable(Variable, Secret);
        try
        {
            Configure(ProcessServer(env: new { FIXTURE_TOKEN = "${env:HERMES_MCP_TEST_UNRELATED}" }));
            await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
            Assert.True(session.HasTool(Prefix + "echo_value"), string.Join(" ", session.Warnings));
            Assert.True(session.HasTool(Prefix + "details"));
            Assert.Contains(session.Warnings, warning => warning.Contains("duplicate"));
            Assert.Contains(session.Warnings, warning => warning.Contains("unsafe"));
            Assert.DoesNotContain(session.Definitions, t => t.Name is Prefix + "test_one" or Prefix + "unsafe" or Prefix + "unsafe_schema");
            Assert.All(session.Definitions, t =>
            {
                Assert.Matches("^[a-zA-Z0-9_]{1,64}$", t.Name);
                Assert.DoesNotContain(Secret, t.Description);
                Assert.DoesNotContain(Secret, t.ParametersJson);
            });
            Assert.Equal(10, session.Definitions.Select(t => t.Name).Distinct().Count());

            using var startup = JsonDocument.Parse(File.ReadLines(Log).First());
            var started = startup.RootElement;
            Assert.False(started.GetProperty("inherited").GetBoolean());
            Assert.Equal(_home.FullName, started.GetProperty("cwd").GetString());
            using var process = Process.GetProcessById(started.GetProperty("started").GetInt32());
            Assert.False(process.HasExited);

            var result = await session.ExecuteAsync(Call("echo_value", """{"value":"sample","password":"hidden"}"""), TestToken);
            Assert.False(result.IsError, result.Content);
            Assert.Contains("echo-value sample ***", result.Content);
            Assert.DoesNotContain(Secret, result.Content);
            Assert.Equal(2, _approvals.Count);
            Assert.All(_approvals, approval => Assert.DoesNotContain(Secret, approval.Details));
            Assert.Contains(Variable, _approvals[0].Details);
            Assert.DoesNotContain("hidden", _approvals[1].Details);
            Assert.Contains("sample", _approvals[1].Details);
            Assert.Contains("echo-value", _approvals[1].Description);

            var details = await session.ExecuteAsync(Call("details"), TestToken);
            Assert.Contains("Row count", details.Content);
            Assert.Contains("""{"count":7}""", details.Content);
            var failure = await session.ExecuteAsync(Call("failed"), TestToken);
            Assert.True(failure.IsError);
            Assert.DoesNotContain("maskedValue", failure.Content);
            var large = await session.ExecuteAsync(Call("large"), TestToken);
            Assert.EndsWith("[MCP result truncated]", large.Content);
            Assert.InRange(large.Content.Length, 64_000, 64_100);

            await session.DisposeAsync();
            Assert.True(process.HasExited);
            Assert.False(session.HasTool(Prefix + "details"));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => session.ExecuteAsync(Call("details"), TestToken));
        }
        finally
        {
            Environment.SetEnvironmentVariable(Variable, previous);
        }
    }

    [Fact]
    public async Task AllowListAndExclusionsApplyToOriginalNamesBeforeRegistration()
    {
        Configure(ProcessServer(tools: new { include = new[] { "echo-*", "d?tails", "failed" }, exclude = "f*" }));
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Assert.Empty(session.Warnings);
        Assert.Equal(new[] { Prefix + "echo_value", Prefix + "details" }, session.Definitions.Select(d => d.Name));
    }

    [Fact]
    public async Task DeclinedOrInvalidCallsDoNotSendToolsCall()
    {
        Configure(ProcessServer(tools: new { include = "details" }));
        await using var session = await McpSession.ConnectAsync(_home.FullName, (request, _) =>
        {
            _approvals.Add(request);
            return Task.FromResult(request.ToolName == "mcp_connect");
        }, TestToken);

        Assert.Empty(session.Warnings);
        foreach (var invalid in new[] { "null", """{"value":"a","value":"b"}""", "[]", "{", new string('a', 128_001) })
            Assert.True((await session.ExecuteAsync(Call("details", invalid), TestToken)).IsError);
        Assert.True((await session.ExecuteAsync(Call("unknown"), TestToken)).IsError);
        Assert.Single(_approvals);

        for (var i = 0; i < 2; i++)
        {
            var result = await session.ExecuteAsync(Call("details"), TestToken);
            Assert.True(result.IsError);
            Assert.Contains("declined", result.Content);
        }
        Assert.Equal(3, _approvals.Count);
        Assert.DoesNotContain("tools/call", await File.ReadAllTextAsync(Log, TestToken));
    }

    [Fact]
    public async Task CancellingDiscoveryStopsTheApprovedProcess()
    {
        Configure(ProcessServer(env: new { FIXTURE_HANG = "1" }));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        var connecting = McpSession.ConnectAsync(_home.FullName, Approve, cts.Token);
        await WaitForRequestAsync("tools/list", connecting, cts.Token);
        using var startup = JsonDocument.Parse(File.ReadLines(Log).First());
        using var process = Process.GetProcessById(startup.RootElement.GetProperty("started").GetInt32());
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.True(process.HasExited);
    }

    [Fact]
    public async Task ToolCallCancellationPropagatesOnceThePeerReceivesTheRequest()
    {
        Configure(ProcessServer(timeout: 30, tools: new { include = "block" }));
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Assert.Empty(session.Warnings);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var pending = session.ExecuteAsync(Call("block"), cts.Token);
        await WaitForRequestAsync("tools/call", pending, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task TimeoutDoesNotRetry()
    {
        Configure(ProcessServer(timeout: 1, tools: new { include = "block" }));
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Assert.Empty(session.Warnings);
        var result = await session.ExecuteAsync(Call("block"), TestToken);
        Assert.True(result.IsError);
        Assert.Contains("timed out", result.Content);
        Assert.Single(File.ReadLines(Log), line => line.Contains("tools/call"));
    }

    [Fact]
    public async Task DisconnectionReturnsUnknownOutcomeAndNeverRetries()
    {
        Configure(ProcessServer(tools: new { include = "disconnect" }));
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Assert.Empty(session.Warnings);
        var result = await session.ExecuteAsync(Call("disconnect"), TestToken);
        Assert.True(result.IsError);
        Assert.Contains("outcome is unknown", result.Content);
        Assert.Single(File.ReadLines(Log), line => line.Contains("tools/call"));
    }

    private static WebApplication Loopback()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        return builder.Build();
    }

    [Fact]
    public async Task HttpStartupDoesNotFollowRedirects()
    {
        var requests = new ConcurrentQueue<string>();
        await using var app = Loopback();
        app.MapPost("/redirect", context =>
        {
            requests.Enqueue("redirect");
            context.Response.Redirect("/other", permanent: false, preserveMethod: true);
            return Task.CompletedTask;
        });
        app.MapMethods("/other", ["GET", "POST"], _ =>
        {
            requests.Enqueue("other");
            return Task.CompletedTask;
        });
        await app.StartAsync(TestToken);
        try
        {
            Configure(new { url = app.Urls.Single() + "/redirect", headers = new { Authorization = "Bearer " + Secret } });
            await using var failed = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
            Assert.Empty(failed.Definitions);
            Assert.DoesNotContain(Secret, Assert.Single(failed.Warnings));
            Assert.Contains("redirect", requests);
            Assert.DoesNotContain("other", requests);
        }
        finally
        {
            await app.StopAsync(TestToken);
        }
    }

    [Fact]
    public async Task StreamableHttpUsesApprovedHeadersAndHidesSecrets()
    {
        var observed = new ConcurrentQueue<string>();
        await using var app = Loopback();
        app.MapPost("/mcp", async context =>
        {
            observed.Enqueue(context.Request.Headers.Authorization.ToString());
            using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var answer = FakeServer.Reply(body.RootElement, Secret);
            if (answer == null)
            {
                context.Response.StatusCode = 202;
                return;
            }
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(answer, context.RequestAborted);
        });
        await app.StartAsync(TestToken);
        var previous = Environment.GetEnvironmentVariable(Variable);
        Environment.SetEnvironmentVariable(Variable, Secret);
        try
        {
            var url = app.Urls.Single() + "/mcp";
            Configure(new
            {
                url,
                headers = new { Authorization = "Bearer ${HERMES_MCP_TEST_UNRELATED}" },
                tools = new { include = "echo-value" }
            });
            await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
            Assert.Empty(session.Warnings);
            Assert.Single(session.Definitions);
            var reply = await session.ExecuteAsync(Call("echo_value", """{"value":"over-http"}"""), TestToken);
            Assert.False(reply.IsError, reply.Content);
            Assert.Contains("echo-value over-http ***", reply.Content);
            Assert.Contains(url, _approvals[0].Details);
            Assert.All(_approvals, approval => Assert.DoesNotContain(Secret, approval.Details));
            Assert.NotEmpty(observed);
            Assert.All(observed, header => Assert.Equal("Bearer " + Secret, header));
        }
        finally
        {
            Environment.SetEnvironmentVariable(Variable, previous);
            await app.StopAsync(TestToken);
        }
    }
}
