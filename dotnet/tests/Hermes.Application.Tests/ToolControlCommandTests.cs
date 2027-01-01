namespace Hermes.Application.Tests;

public sealed class ToolControlCommandTests
{
    [Theory]
    [InlineData("/tools", "Catalog")]
    [InlineData("  /TOOLS list ", "Groups")]
    [InlineData("/toolsets", "Groups")]
    [InlineData("/toolsets list", "Groups")]
    [InlineData("/mcp", "Mcp")]
    [InlineData("/MCP status", "Mcp")]
    [InlineData("/mcp list", "Mcp")]
    [InlineData("/reload", "Reload")]
    [InlineData("/reload mcp", "ReloadMcp")]
    [InlineData("/RELOAD-MCP", "ReloadMcp")]
    [InlineData("/reload skills", "ReloadSkills")]
    [InlineData("/reload-skills", "ReloadSkills")]
    public void ReadOnlyFormsAreExplicit(string line, string kind)
    {
        Assert.True(ToolControlCommand.Matches(line));
        var parsed = ToolControlCommand.Parse(line);
        Assert.Equal(kind, parsed.Kind.ToString());
        Assert.False(parsed.ChangesPolicy);
    }

    [Theory]
    [InlineData("/tools disable files terminal", Toolset.Files | Toolset.Terminal)]
    [InlineData("/TOOLS ENABLE board,MCP a2a", Toolset.Board | Toolset.Mcp | Toolset.A2A)]
    [InlineData("/tools disable files, terminal", Toolset.Files | Toolset.Terminal)]
    [InlineData("/tools enable skills", Toolset.Skills)]
    public void PolicyUsesOnlyNamedGroups(string line, Toolset expected)
    {
        var command = ToolControlCommand.Parse(line);
        Assert.True(command.ChangesPolicy);
        Assert.Equal(expected, command.Groups);
    }

    [Theory]
    [InlineData("/tools disable")]
    [InlineData("/tools enable")]
    [InlineData("/tools enable all")]
    [InlineData("/tools disable none")]
    [InlineData("/tools disable 1")]
    [InlineData("/tools enable 64,files")]
    [InlineData("/tools enable read_file")]
    [InlineData("/tools enable mcp__demo__secret")]
    [InlineData("/tools enable Files,,memory")]
    [InlineData("/tools disable Files,files")]
    [InlineData("/tools install files")]
    [InlineData("/tools enable files\n/mcp")]
    [InlineData("/tools\tenable files")]
    [InlineData("/tools enable web\u202e")]
    [InlineData("/tools enable files --yes")]
    [InlineData("/mcp add anything")]
    [InlineData("/mcp connect")]
    [InlineData("/toolsets enable terminal")]
    [InlineData("/reload env")]
    [InlineData("/reload mcp always")]
    [InlineData("/reload-skills now")]
    public void MalformedCommandsAreReservedAndRejected(string line)
    {
        Assert.True(ToolControlCommand.Matches(line));
        Assert.Throws<ArgumentException>(() => ToolControlCommand.Parse(line));
    }

    [Theory]
    [InlineData("text /tools")]
    [InlineData("/toolsetsx")]
    [InlineData("/toolshed")]
    [InlineData("/reload-plugin")]
    [InlineData("//mcp")]
    public void UnrelatedTextIsNotReserved(string line) => Assert.False(ToolControlCommand.Matches(line));
}
