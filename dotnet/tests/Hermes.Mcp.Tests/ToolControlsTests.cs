namespace Hermes.Mcp.Tests;

public sealed partial class McpTests
{
    [Fact]
    public void ToolControlsInspectOnlyCountsWithoutResolvingCredentialsOrLaunchingAProgram()
    {
        const string json = """
            {
              "enabled": true,
              "mcp_servers": {
                "private-name": {
                  "command": "private-executable",
                  "env": { "ACCESS": "${env:UNSET_MCP_FIXTURE}" },
                  "tools": { "resources": true }
                },
                "inactive": { "command": "ignored", "enabled": false, "tools": { "prompts": true } },
                "http": {
                  "url": "https://private.example.invalid/path",
                  "headers": { "Authorization": "Bearer ${UNSET_MCP_FIXTURE}" },
                  "tools": { "prompts": true }
                }
              }
            }
            """;
        var report = McpSession.InspectConfiguration(json);
        Assert.Equal(new McpConfigurationSummary(true, 3, 2, 1, 1, 1, 1), report);
        Assert.DoesNotContain("private", report.ToString());
        Assert.DoesNotContain("UNSET_MCP_FIXTURE", report.ToString());
        Assert.Equal(new McpConfigurationSummary(false, 0, 0, 0, 0, 0, 0), McpSession.InspectConfiguration("{}"));
    }

    [Fact]
    public void ToolControlsDoNotTrustInvalidEntriesEvenWhenDisabled()
    {
        const string invalid = """{"enabled":false,"mcp_servers":{"a":{"command":"relative/path","enabled":false}}}""";
        Assert.Throws<InvalidDataException>(() => McpSession.InspectConfiguration(invalid));
    }
}
