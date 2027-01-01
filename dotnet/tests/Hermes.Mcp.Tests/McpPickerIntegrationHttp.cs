using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Hermes.Mcp.Tests;

public sealed partial class McpTests
{
    private const string PickerName = "fixture-name";

    // A stateful loopback MCP endpoint. Each initialize must receive its own DELETE.
    private sealed class PickerPeer(bool secondary = false)
    {
        private readonly ConcurrentDictionary<string, byte> _sessions = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> _events = new();
        private int _next;
        private int _catalog;
        internal int Catalog { get => Volatile.Read(ref _catalog); set => Volatile.Write(ref _catalog, value); }
        internal string[] Sessions => _sessions.Keys.Order(StringComparer.Ordinal).ToArray();
        internal string[] Events => _events.ToArray();

        internal void Map(WebApplication app, string path) =>
            app.MapMethods(path, ["GET", "POST", "DELETE"], HandleAsync);

        private async Task HandleAsync(HttpContext context)
        {
            var http = context.Request;
            var ct = context.RequestAborted;
            var session = http.Headers["Mcp-Session-Id"].ToString();
            if (http.Method != "POST")
            {
                _events.Enqueue(http.Method);
                context.Response.StatusCode = http.Method == "DELETE" && _sessions.TryRemove(session, out _) ? 204 : 405;
                return;
            }

            using var doc = await JsonDocument.ParseAsync(http.Body, cancellationToken: ct);
            var message = doc.RootElement;
            string method = message.GetProperty("method").GetString()!;
            message.TryGetProperty("params", out var args);
            if (method == "initialize")
            {
                session = "probe-" + Interlocked.Increment(ref _next);
                _sessions.TryAdd(session, 0);
                context.Response.Headers["Mcp-Session-Id"] = session;
            }
            else if (!_sessions.ContainsKey(session))
            {
                _events.Enqueue("unknown-session");
                context.Response.StatusCode = 404;
                return;
            }

            if (!message.TryGetProperty("id", out var id))
            {
                _events.Enqueue(method);
                context.Response.StatusCode = 202;
                return;
            }

            object Tool(string name) => new
            {
                name, description = "fixture-private-description", inputSchema = new { type = "object" }
            };
            object result;
            switch (method)
            {
                case "initialize":
                    var version = args.GetProperty("protocolVersion").GetString();
                    _events.Enqueue(method + ":" + version);
                    result = new
                    {
                        protocolVersion = version,
                        capabilities = new { tools = new { listChanged = false } },
                        serverInfo = new { name = "fixture", version = "1" }
                    };
                    break;
                case "tools/list":
                    string? cursor = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("cursor", out var value)
                        ? value.GetString() : null;
                    _events.Enqueue(method + ":" + cursor);
                    if (Catalog == 3) result = new { tools = UtilityNames.Select(Tool) };
                    else if (secondary) result = new { tools = new[] { Tool("ping") } };
                    else if (cursor == null)
                    {
                        string echo = Catalog == 2 ? "echo_value" : "echo-value";
                        result = new { tools = new[] { Tool(echo), Tool("echo-private"), Tool("outside") }, nextCursor = "second" };
                    }
                    else
                    {
                        var tools = new List<object> { Tool("details") };
                        if (Catalog != 0) tools.Add(Tool("echo-future"));
                        result = new { tools };
                    }
                    break;
                case "tools/call":
                    string name = args.GetProperty("name").GetString()!;
                    _events.Enqueue(method + ":" + name);
                    result = new { content = new[] { new { type = "text", text = name } } };
                    break;
                default:
                    _events.Enqueue(method);
                    context.Response.StatusCode = 400;
                    return;
            }
            await context.Response.WriteAsJsonAsync(new { jsonrpc = "2.0", id, result }, ct);
        }
    }

    private static string PickerJson(WebApplication app)
    {
        var url = app.Urls.Single();
        return JsonSerializer.Serialize(new
        {
            enabled = true,
            mcp_servers = new Dictionary<string, object>
            {
                [PickerName] = new
                {
                    url = url + "/primary",
                    tools = new { include = new[] { "echo-*", "echo_*", "details" }, exclude = "echo-private*" }
                },
                ["other"] = new { url = url + "/secondary" }
            }
        });
    }

    private async Task<McpToolList> PickerProbeAsync(string json)
    {
        var result = await McpSession.ProbeToolsAsync(json, PickerName, Approve, text => text, () => { }, TestToken);
        Assert.NotNull(result);
        Assert.DoesNotContain("fixture-private", JsonSerializer.Serialize(result));
        return result;
    }

    private static readonly string[] UtilityNames = ["list_resources", "read_resource", "list_prompts", "get_prompt"];

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task McpPickerIntegrationMasksCannotRedirectSdkUtilitiesToOrdinaryTools(bool masked, bool utilities)
    {
        await using var app = Loopback();
        var primary = new PickerPeer { Catalog = 3 };
        primary.Map(app, "/primary");
        await app.StartAsync(TestToken);
        object policy = masked
            ? new { resources = utilities, prompts = utilities, selected = UtilityNames }
            : new { resources = utilities, prompts = utilities };
        Configure(new { url = app.Urls.Single() + "/primary", tools = policy });
        await using (var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken))
        {
            if (masked && utilities)
            {
                Assert.Empty(session.Definitions);
                Assert.Equal(4, session.Warnings.Count);
                foreach (var name in UtilityNames)
                    Assert.True((await session.ExecuteAsync(Call(name), TestToken)).IsError);
                Assert.DoesNotContain(primary.Events, e => e.StartsWith("tools/call:", StringComparison.Ordinal));
                Assert.Single(_approvals);
            }
            else
            {
                Assert.Empty(session.Warnings);
                Assert.Equal(UtilityNames.Select(n => Prefix + n).Order(), session.Definitions.Select(d => d.Name).Order());
                Assert.False((await session.ExecuteAsync(Call("read_resource"), TestToken)).IsError);
                Assert.Contains("tools/call:read_resource", primary.Events);
            }
        }
        Assert.Empty(primary.Sessions);
    }

    [Fact]
    public async Task McpPickerIntegrationManualMaskCannotWidenTheOriginalPatterns()
    {
        await using var app = Loopback();
        var primary = new PickerPeer();
        primary.Map(app, "/primary");
        await app.StartAsync(TestToken);
        Configure(new
        {
            url = app.Urls.Single() + "/primary",
            tools = new
            {
                include = new[] { "echo-*", "details" }, exclude = "echo-private*",
                selected = new[] { "echo-value", "echo-private", "outside", "DETAILS" }
            }
        });
        await using (var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken))
        {
            Assert.Empty(session.Warnings);
            Assert.Equal(Prefix + "echo_value", Assert.Single(session.Definitions).Name);
            Assert.Single(primary.Sessions);
            var events = primary.Events;
            foreach (var unavailable in new[] { "echo_private", "outside", "details" })
                Assert.True((await session.ExecuteAsync(Call(unavailable), TestToken)).IsError);
            Assert.Equal(events, primary.Events);
            Assert.Single(_approvals);
        }
        Assert.Empty(primary.Sessions);
        Assert.Equal("DELETE", primary.Events[^1]);
    }

    [Fact]
    public async Task McpPickerIntegrationDiscoveryIsIndependentAndSaveChangesOnlyFutureCatalogs()
    {
        await using var app = Loopback();
        var primary = new PickerPeer();
        var other = new PickerPeer(secondary: true);
        primary.Map(app, "/primary");
        other.Map(app, "/secondary");
        await app.StartAsync(TestToken);

        var json = PickerJson(app);
        await File.WriteAllTextAsync(Profile, json, TestToken);
        var offline = McpPickerPolicy.Inspect(json);
        Assert.Equal(2, offline.Servers.Count);
        Assert.DoesNotContain(app.Urls.Single(), JsonSerializer.Serialize(offline));
        Assert.Empty(primary.Events);
        Assert.Empty(other.Events);
        var inspected = await PickerProbeAsync(json);
        Assert.Equal(["details", "echo-value"], inspected.Tools.Select(row => row.Name).Order(StringComparer.Ordinal));
        Assert.All(inspected.Tools, row => Assert.True(row.Selected));
        Assert.Equal(0, inspected.Unavailable);
        var approval = Assert.Single(_approvals);
        Assert.Equal("mcp_connect", approval.ToolName);
        Assert.Contains(app.Urls.Single() + "/primary", approval.Details);
        Assert.DoesNotContain("/secondary", approval.Details);
        Assert.Equal(["initialize:2025-11-25", "notifications/initialized", "tools/list:", "tools/list:second", "DELETE"],
            primary.Events);
        Assert.Empty(primary.Sessions);
        Assert.Empty(other.Events);
        Assert.Equal(json, await File.ReadAllTextAsync(Profile, TestToken));

        await using var active = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Assert.Empty(active.Warnings);
        var owner = Assert.Single(primary.Sessions);
        Assert.Single(other.Sessions);
        Assert.True(active.HasTool(Prefix + "details"));
        Assert.True(active.HasTool(Prefix + "echo_value"));
        Assert.True(active.HasTool("mcp__other__ping"));
        Assert.Equal(3, active.Definitions.Count);

        var saved = McpPickerPolicy.SelectTools(json, PickerName, ["echo-value"]);
        await File.WriteAllTextAsync(Profile, saved, TestToken);
        primary.Catalog = 1;
        var before = other.Events;
        var again = await PickerProbeAsync(saved);
        Assert.Equal(before, other.Events);
        Assert.Equal(owner, Assert.Single(primary.Sessions));
        Assert.Equal(["details", "echo-future", "echo-value"], again.Tools.Select(row => row.Name).Order(StringComparer.Ordinal));
        Assert.Equal("echo-value", Assert.Single(again.Tools, row => row.Selected).Name);
        Assert.Equal(0, again.Unavailable);

        await using (var fresh = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken))
        {
            Assert.Empty(fresh.Warnings);
            Assert.Equal([Prefix + "echo_value", "mcp__other__ping"], fresh.Definitions.Select(tool => tool.Name));
            int approvals = _approvals.Count;
            var requests = primary.Events;
            foreach (var missing in new[] { "echo_future", "details", "echo_private", "outside" })
                Assert.True((await fresh.ExecuteAsync(Call(missing), TestToken)).IsError);
            Assert.Equal(requests, primary.Events);
            Assert.Equal(approvals, _approvals.Count);
            var approved = await fresh.ExecuteAsync(Call("echo_value"), TestToken);
            Assert.False(approved.IsError);
            Assert.Equal("tools/call:echo-value", primary.Events[^1]);
            var retained = await active.ExecuteAsync(Call("details"), TestToken);
            Assert.False(retained.IsError);
            Assert.Equal("tools/call:details", primary.Events[^1]);
            Assert.Equal(approvals + 2, _approvals.Count);
        }
        Assert.Equal(owner, Assert.Single(primary.Sessions));
        await active.DisposeAsync();
        Assert.Empty(primary.Sessions);
        Assert.Empty(other.Sessions);
    }

    [Fact]
    public async Task McpPickerIntegrationOwnerChangeBetweenPagesReleasesOnlyTheProbe()
    {
        await using var app = Loopback();
        var primary = new PickerPeer();
        var other = new PickerPeer(secondary: true);
        primary.Map(app, "/primary");
        other.Map(app, "/secondary");
        await app.StartAsync(TestToken);
        string json = PickerJson(app);
        await File.WriteAllTextAsync(Profile, json, TestToken);
        await using var running = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        string retained = Assert.Single(primary.Sessions);
        int start = primary.Events.Length;
        var unchanged = other.Events;
        void RequireCurrent()
        {
            if (primary.Events.Skip(start).Contains("tools/list:"))
                throw new InvalidOperationException("picker-private-owner-changed");
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            McpSession.ProbeToolsAsync(json, PickerName, Approve, text => text, RequireCurrent, TestToken));
        Assert.DoesNotContain("picker-private", failure.ToString());
        Assert.Null(failure.InnerException);
        Assert.Equal(["initialize:2025-11-25", "notifications/initialized", "tools/list:", "DELETE"],
            primary.Events.Skip(start));
        Assert.Equal(retained, Assert.Single(primary.Sessions));
        Assert.Equal(unchanged, other.Events);
        Assert.Equal(json, await File.ReadAllTextAsync(Profile, TestToken));
        Assert.False((await running.ExecuteAsync(Call("details"), TestToken)).IsError);
    }

    [Fact]
    public async Task McpPickerIntegrationRenamedRawToolCannotInheritPermissionByWireAliasOrRestart()
    {
        await using var app = Loopback();
        var primary = new PickerPeer();
        primary.Map(app, "/primary");
        var other = new PickerPeer(secondary: true);
        other.Map(app, "/secondary");
        await app.StartAsync(TestToken);
        var json = PickerJson(app);
        var initial = await PickerProbeAsync(json);
        Assert.Contains(initial.Tools, row => row.Name == "echo-value");
        string saved = McpPickerPolicy.SelectTools(json, PickerName, ["echo-value"]);
        primary.Catalog = 2;
        var replacement = await PickerProbeAsync(saved);
        Assert.Equal(1, replacement.Unavailable);
        Assert.Contains(replacement.Tools, row => row.Name == "echo_value");
        Assert.All(replacement.Tools, row => Assert.False(row.Selected));

        string disabled = McpPickerPolicy.SetEnabled(saved, PickerName, false);
        await File.WriteAllTextAsync(Profile, disabled, TestToken);
        var seen = primary.Events;
        await using (var off = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken))
        {
            Assert.Equal("mcp__other__ping", Assert.Single(off.Definitions).Name);
            Assert.Equal(seen, primary.Events);
        }

        string reenabled = McpPickerPolicy.SetEnabled(disabled, PickerName, true);
        await File.WriteAllTextAsync(Profile, reenabled, TestToken);
        await using (var masked = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken))
        {
            Assert.Equal("mcp__other__ping", Assert.Single(masked.Definitions).Name);
            Assert.True((await masked.ExecuteAsync(Call("echo_value"), TestToken)).IsError);
            Assert.DoesNotContain(primary.Events, method => method.StartsWith("tools/call", StringComparison.Ordinal));
        }
        string updated = McpPickerPolicy.SelectTools(reenabled, PickerName, ["details"]);
        var reviewed = await PickerProbeAsync(updated);
        Assert.Equal(0, reviewed.Unavailable);
        Assert.Equal("details", Assert.Single(reviewed.Tools, row => row.Selected).Name);
        Assert.Empty(primary.Sessions);
        Assert.Empty(other.Sessions);
    }
}
