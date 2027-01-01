using System.Text.Json;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData("/mcp")]
    [InlineData("/mcp list")]
    [InlineData("/reload")]
    [InlineData("/reload mcp")]
    [InlineData("/reload-mcp")]
    public async Task ToolControlsMcpInspectionHasNoExecutableCredentialOrNetworkSideEffects(string command)
    {
        string marker = Path.Combine(_root.FullName, "started");
        string program = Path.Combine(_root.FullName, "private-program");
        if (!OperatingSystem.IsWindows())
        {
            File.WriteAllText(program, "#!/bin/sh\nprintf x > \"$0.started\"\n");
            File.SetUnixFileMode(program, UnixFileMode.UserExecute | UnixFileMode.UserRead);
            marker = program + ".started";
        }
        var config = new
        {
            enabled = true,
            mcp_servers = new
            {
                private_name = new
                {
                    command = program, env = new { PRIVATE = "${env:UNSET_MCP_FIXTURE}" },
                    tools = new { prompts = true }
                },
                http = new { url = "https://private.example.invalid/", headers = new { Authorization = "Bearer ${PRIVATE_TOKEN}" } }
            }
        };
        var path = Path.Combine(_profile.Home, "mcp.json");
        var data = JsonSerializer.Serialize(config);
        File.WriteAllText(path, data);
        _host.ConfigureTemporary(_host.Settings with { KeyVariable = "UNAVAILABLE_TEST_KEY" });
        var result = await ToolControl(command, (_, _) => throw new InvalidOperationException("No approvals expected."));
        Assert.False(result.Changed);
        Assert.Contains("2 of 2 server entries enabled", result.Body);
        Assert.Contains("1 local", result.Body);
        Assert.Contains("1 HTTP", result.Body);
        Assert.Contains("No servers started", result.Body);
        Assert.DoesNotContain("private", result.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UNSET_MCP_FIXTURE", result.Body);
        Assert.DoesNotContain(_profile.Home, result.Body);
        Assert.False(File.Exists(marker));
        Assert.Equal(data, File.ReadAllText(path));
        Assert.Empty(_provider.Requests);
        Assert.Empty(_host.Store.List());
    }

    [Theory]
    [InlineData("broken")]
    [InlineData("large")]
    [InlineData("malformed variable")]
    [InlineData("wrong type")]
    [InlineData("linked")]
    public async Task ToolControlsDoNotTrustOrDisplayBrokenMcpFiles(string reason)
    {
        var path = Path.Combine(_profile.Home, "mcp.json");
        string source = reason switch
        {
            "large" => "private" + new string('x', 262144),
            "malformed variable" => """{"mcp_servers":{"private":{"command":"demo","env":{"A":"${private string}"}}}}""",
            "wrong type" => """{"mcp_servers":{"private":{"command":[]}}}""",
            _ => "private"
        };
        if (reason == "linked")
        {
            if (OperatingSystem.IsWindows()) return;
            var target = Path.Combine(_root.FullName, "private.json");
            File.WriteAllText(target, """{"enabled":true,"mcp_servers":{}}""");
            File.CreateSymbolicLink(path, target);
        }
        else File.WriteAllText(path, source);
        var report = await ToolControl("/mcp");
        Assert.Contains("Unable to verify mcp.json", report.Body);
        Assert.DoesNotContain("private", report.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_root.FullName, report.Body);
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task ToolControlsDescribeOnlyEligibleLocalToolsAndCanFilterGroupStatus()
    {
        _host.Configure(_host.Settings with { DisabledToolsets = Toolset.Terminal | Toolset.Skills });
        var catalog = await ToolControl("/tools");
        Assert.Contains("read_file", catalog.Body);
        Assert.DoesNotContain("skills_list", catalog.Body);
        Assert.DoesNotContain("process_manage", catalog.Body);
        Assert.DoesNotContain("mcp__", catalog.Body);
        var status = await ToolControl("/tools list terminal,files");
        Assert.Contains("files", status.Body);
        Assert.Contains("terminal", status.Body);
        Assert.Contains("disabled", status.Body);
        Assert.DoesNotContain("memory", status.Body);
        var all = await ToolControl("/toolsets");
        foreach (var group in ToolControlCommand.Names)
            Assert.Contains(group.ToString().ToLowerInvariant(), all.Body);
        var directory = Directory.CreateDirectory(Path.Combine(_profile.Home, "skills", "offline"));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "SKILL.md"),
            "---\nname: offline\ndescription: private\n---\n\nNever run this.", Token);
        var skills = await ToolControl("/reload skills");
        Assert.Contains("1 local", skills.Body);
        Assert.DoesNotContain("private", skills.Body);
        Assert.DoesNotContain("MCP group", skills.Body);
        Assert.Empty(_provider.Requests);
        Assert.Empty(_host.Store.List());
    }
}

public sealed partial class WorkspaceReferencesTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ToolControlsDoNotOpenPipesOrHardLinkedMcpConfiguration(bool pipe)
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_host.Profile.Home, "mcp.json");
        if (pipe) Assert.Equal(0, MakeFifo(path, 0x180));
        else Assert.Equal(0, MakeHardLink(Put("other.json", "{}"), path));
        var report = await _host.ReviewToolControlsAsync(ToolControlCommand.Parse("/mcp"), _id, _workspace, null, token: Token);
        Assert.Contains("Unable to verify mcp.json", report.Body);
        Assert.Equal(0, _providerCalls);
    }
}
