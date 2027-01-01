using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace Hermes.Mcp.Tests;

public sealed partial class McpTests
{
    [Fact]
    public async Task McpPickerIntegrationUtilityMaskKeepsPerSessionListPermissionsAndCanSelectNothing()
    {
        var requests = new ConcurrentQueue<string>();
        await using var app = UtilityEndpoint(() => "both", requests);
        await app.StartAsync(TestToken);
        Configure(EndpointConfig(app));
        var json = await File.ReadAllTextAsync(Profile, TestToken);
        var inspection = await PickerProbeAsync(json);
        Assert.Equal(4, inspection.Tools.Count);
        Assert.All(inspection.Tools, row => Assert.True(row.Selected));
        Assert.Contains(new McpToolInfo("list_resources", true), inspection.Tools);
        Assert.Contains(new McpToolInfo("read_resource", true, "list_resources"), inspection.Tools);
        Assert.Contains(new McpToolInfo("list_prompts", true), inspection.Tools);
        Assert.Contains(new McpToolInfo("get_prompt", true, "list_prompts"), inspection.Tools);
        Assert.Equal(["initialize", "notifications/initialized"], requests.ToArray());

        string saved = McpPickerPolicy.SelectTools(json, PickerName, ["list_resources", "read_resource", "list_prompts"]);
        await File.WriteAllTextAsync(Profile, saved, TestToken);
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Assert.Empty(session.Warnings);
        Assert.Equal(["list_resources", "read_resource", "list_prompts"],
            session.Definitions.Select(tool => tool.Name[Prefix.Length..]));
        var before = requests.ToArray();
        Assert.True((await session.ExecuteAsync(Call("read_resource", Alpha), TestToken)).IsError);
        Assert.True((await session.ExecuteAsync(Call("get_prompt", Draft), TestToken)).IsError);
        Assert.Equal(before, requests.ToArray());
        await RunUtility(session, "list_resources");
        await RunUtility(session, "read_resource", Alpha);
        await RunUtility(session, "list_prompts");
        Assert.True((await session.ExecuteAsync(Call("get_prompt", Draft), TestToken)).IsError);
        Assert.DoesNotContain("prompts/get", requests);
        Assert.Equal(1, requests.Count(method => method == "resources/read"));

        string empty = McpPickerPolicy.SelectTools(saved, PickerName, []);
        await File.WriteAllTextAsync(Profile, empty, TestToken);
        var uncheckedTools = await PickerProbeAsync(empty);
        Assert.Equal(4, uncheckedTools.Tools.Count);
        Assert.All(uncheckedTools.Tools, row => Assert.False(row.Selected));
        await using var fresh = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Assert.Empty(fresh.Definitions);
        before = requests.ToArray();
        Assert.True((await fresh.ExecuteAsync(Call("list_resources"), TestToken)).IsError);
        Assert.Equal(before, requests.ToArray());
        await RunUtility(session, "read_resource", Alpha);
        Assert.Equal(2, requests.Count(method => method == "resources/read"));
    }

    [Fact]
    public async Task McpPickerIntegrationManualOrphansCannotMakeUtilityReadsAvailable()
    {
        var requests = new ConcurrentQueue<string>();
        await using var app = UtilityEndpoint(() => "both", requests);
        await app.StartAsync(TestToken);
        Configure(EndpointConfig(app, new
        {
            prompts = true, resources = true, selected = new[] { "get_prompt", "read_resource" }
        }));
        await using var session = await McpSession.ConnectAsync(_home.FullName, Approve, TestToken);
        Assert.Empty(session.Definitions);
        Assert.True((await session.ExecuteAsync(Call("read_resource", Alpha), TestToken)).IsError);
        Assert.True((await session.ExecuteAsync(Call("get_prompt", Draft), TestToken)).IsError);
        Assert.DoesNotContain("prompts/get", requests);
        Assert.DoesNotContain("resources/read", requests);
    }

    [Fact]
    public async Task McpPickerIntegrationDeclinedProbeNeverStartsTheProcessOrAltersSelection()
    {
        Configure(ProcessServer(tools: new { selected = Array.Empty<string>() }));
        string json = await File.ReadAllTextAsync(Profile, TestToken);
        int approvals = 0;
        var result = await McpSession.ProbeToolsAsync(json, PickerName, (request, _) =>
        {
            Assert.Equal("mcp_connect", request.ToolName);
            Assert.False(File.Exists(Log));
            approvals++;
            return Task.FromResult(false);
        }, text => text, () => { }, TestToken);
        Assert.Null(result);
        Assert.Equal(1, approvals);
        Assert.False(File.Exists(Log));
        Assert.Equal(json, await File.ReadAllTextAsync(Profile, TestToken));
    }

    [Fact]
    public async Task McpPickerIntegrationCancellingAnApprovedStdioProbeReapsTheChild()
    {
        Configure(ProcessServer(tools: new { include = "details" }, env: new { FIXTURE_HANG = "1" }));
        string json = await File.ReadAllTextAsync(Profile, TestToken);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        stop.CancelAfter(TimeSpan.FromSeconds(30));
        var probe = McpSession.ProbeToolsAsync(json, PickerName, Approve, text => text, () => { }, stop.Token);
        await WaitForRequestAsync("tools/list", probe, stop.Token);
        using var startup = JsonDocument.Parse(File.ReadLines(Log).First());
        using var child = Process.GetProcessById(startup.RootElement.GetProperty("started").GetInt32());
        Assert.False(child.HasExited);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            probe.WaitAsync(TimeSpan.FromSeconds(15), TestToken));
        Assert.True(child.HasExited);
        Assert.Single(_approvals);
        Assert.DoesNotContain("tools/call", await File.ReadAllTextAsync(Log, TestToken));
        Assert.Equal(json, await File.ReadAllTextAsync(Profile, TestToken));
    }

    [Theory]
    [InlineData("log")]
    [InlineData("change")]
    public async Task McpPickerIntegrationStdioNotificationsNeverRunToolsOrTriggerAutomaticRediscovery(string mode)
    {
        Configure(ProcessServer(tools: new { selected = new[] { "echo-value" } }, env: new { FIXTURE_PICKER = mode }));
        string json = await File.ReadAllTextAsync(Profile, TestToken);
        if (mode == "change")
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => PickerProbeAsync(json));
            Assert.Null(failure.InnerException);
            Assert.DoesNotContain("picker-private", failure.ToString());
        }
        else
        {
            var result = await PickerProbeAsync(json);
            Assert.Equal(2, result.Tools.Count);
            Assert.Contains(new McpToolInfo("echo-value", true), result.Tools);
            Assert.Contains(new McpToolInfo("details", false), result.Tools);
            Assert.DoesNotContain("picker-private", JsonSerializer.Serialize(result));
        }
        var events = await File.ReadAllLinesAsync(Log, TestToken);
        var processId = JsonSerializer.Deserialize<JsonElement>(events[0]).GetProperty("started").GetInt32();
        try
        {
            using var child = Process.GetProcessById(processId);
            Assert.True(child.HasExited, "The probe should have released the stdio peer.");
        }
        catch (ArgumentException) { } // The OS has already reaped the process.
        var methods = events.Skip(1).Select(line => JsonSerializer.Deserialize<JsonElement>(line)
            .GetProperty("method").GetString()).ToArray();
        Assert.Equal("initialize", methods[0]);
        Assert.Equal("notifications/initialized", methods[1]);
        Assert.InRange(methods.Count(method => method == "tools/list"), mode == "change" ? 1 : 2, 2);
        Assert.All(methods.Skip(2), method => Assert.True(method is "tools/list" or "notifications/cancelled"));
        Assert.Single(_approvals);
        Assert.DoesNotContain("picker-private", JsonSerializer.Serialize(_approvals));
        Assert.Equal(json, await File.ReadAllTextAsync(Profile, TestToken));
    }
}
