using System.Text.Json;
using Hermes.Core;
using Hermes.Mcp;
using Hermes.Mcp.Fixture;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private string McpPeerLog => Path.Combine(_root.FullName, "mcp-fixture.jsonl");

    private string StartPickerFixture()
    {
        var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!,
            "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var json = JsonSerializer.Serialize(new
        {
            enabled = true,
            mcp_servers = new
            {
                peer = new
                {
                    command = path,
                    args = new[] { typeof(FakeServer).Assembly.Location, McpPeerLog },
                    env = new { FIXTURE_TOKEN = "private-fixture-value" },
                    tools = new { include = new[] { "details", "echo-*", "failed" }, exclude = "failed" }
                },
                idle = new { command = "private-notes-fixture" }
            }
        });
        SavePickerConfig(json);
        return json;
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("decline-save")]
    [InlineData("empty")]
    [InlineData("save")]
    public async Task McpPickerProbesOnlyOnePeerAndClosesItBeforeSeparatePolicyApproval(string action)
    {
        string json = StartPickerFixture();
        using var picker = await OpenPicker();
        var server = picker.Inventory.Servers.Single(s => s.Name == "peer");
        int reviews = 0;
        var probe = await picker.ProbeAsync(server, (request, _) =>
        {
            Assert.Equal(0, reviews++);
            Assert.Equal("mcp_connect", request.ToolName);
            Assert.StartsWith("Profile   default\nServer   peer\n", request.Details);
            Assert.Contains("Hermes.Mcp.Fixture.dll", request.Details);
            Assert.DoesNotContain("private-", request.Details);
            Assert.False(File.Exists(McpPeerLog));
            return Task.FromResult(action != "decline");
        }, Token);
        Assert.Equal(1, reviews);
        Assert.Equal(json, File.ReadAllText(McpPath));
        if (action == "decline")
        {
            Assert.Null(probe);
            Assert.False(File.Exists(McpPeerLog));
            await Assert.ThrowsAsync<InvalidOperationException>(() => picker.ProbeAsync(server, Allow, Token));
            return;
        }

        Assert.NotNull(probe);
        Assert.Equal(["details", "echo-value"], probe.Tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        var events = File.ReadAllLines(McpPeerLog);
        Assert.Equal(["initialize", "notifications/initialized", "tools/list", "tools/list"],
            events.Skip(1).Select(line => JsonSerializer.Deserialize<JsonElement>(line).GetProperty("method").GetString()));
        Assert.Contains("started", events[0]);
        string[] names = action == "empty" ? [] : ["details"];
        bool changed = await picker.SelectToolsAsync(server, probe, names, (request, _) =>
        {
            Assert.Equal(1, reviews++);
            Assert.Equal("mcp_policy", request.ToolName);
            Assert.Contains("echo-value", request.Details);
            Assert.Contains("details", request.Details);
            Assert.Contains($"Keep only {names.Length} of 2", request.Details);
            Assert.DoesNotContain("private-", request.Details);
            Assert.DoesNotContain("Hermes.Mcp.Fixture.dll", request.Details);
            Assert.Equal(json, File.ReadAllText(McpPath));
            return Task.FromResult(action != "decline-save");
        }, Token);
        Assert.Equal(2, reviews);
        Assert.Equal(action != "decline-save", changed);
        var saved = File.ReadAllText(McpPath);
        if (!changed) Assert.Equal(json, saved);
        else
        {
            var tools = JsonSerializer.Deserialize<JsonElement>(saved)
                .GetProperty("mcp_servers").GetProperty("peer").GetProperty("tools");
            Assert.Equal(names, tools.GetProperty("selected").Deserialize<string[]>());
            Assert.Equal("failed", tools.GetProperty("exclude").GetString());
            Assert.Contains("private-fixture-value", saved);
        }
        Assert.Equal(events, File.ReadAllLines(McpPeerLog));
        Assert.Empty(_routes);
    }

    [Theory]
    [InlineData("forged-server")]
    [InlineData("forged-probe")]
    [InlineData("unknown")]
    [InlineData("other-server")]
    [InlineData("duplicate")]
    [InlineData("stale")]
    public async Task McpPickerCannotTurnDiscoveryIntoAnotherPermission(string change)
    {
        var json = StartPickerFixture();
        using var picker = await OpenPicker();
        var row = picker.Inventory.Servers.Single(s => s.Name == "peer");
        var probe = await picker.ProbeAsync(row, Allow, Token);
        Assert.NotNull(probe);
        string[] selected = ["details"];
        switch (change)
        {
            case "forged-server": row = row with { }; break;
            case "forged-probe": probe = probe with { }; break;
            case "unknown": selected = ["failed"]; break;
            case "other-server": row = picker.Inventory.Servers.Single(s => s.Name == "idle"); break;
            case "duplicate": selected = ["details", "details"]; break;
            case "stale": SavePickerConfig(); json = McpConfig; break;
        }
        int attempts = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => picker.SelectToolsAsync(row, probe, selected, (_, _) =>
        {
            attempts++;
            return Task.FromResult(true);
        }, Token));
        Assert.Equal(0, attempts);
        Assert.Equal(json, File.ReadAllText(McpPath));
    }
}
