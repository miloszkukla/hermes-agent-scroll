using System.Text.Json;

namespace Hermes.Cli.Tests;

public sealed class CodePreferenceTests
{
    [Fact]
    public async Task EnablingAnOperatorOwnedRouteDoesNotExecuteItsInterpreter()
    {
        using var f = new CliFixture();
        Assert.Null(f.Profile.Load().Code);
        string interpreter = Path.Combine(f.Root, "synthetic-python.exe");
        string settings = JsonSerializer.Serialize(new { interpreter, timeoutSeconds = 15, maxToolCalls = 0 });
        await f.Ok("config", "set", "code", settings);
        var saved = (await f.Ok("config", "get", "execute-code", "--json")).Json;
        Assert.Equal(interpreter, saved.GetProperty("interpreter").GetString());
        Assert.Equal(15, saved.GetProperty("timeoutSeconds").GetInt32());
        Assert.Equal(0, saved.GetProperty("maxToolCalls").GetInt32());

        async Task<bool> IsOfferedAsync(params string[] args)
        {
            var list = await f.Ok(["tools", "--json", "--workspace", f.Workspace, .. args]);
            return list.Json.EnumerateArray().Any(item => item.GetProperty("name").GetString() == "execute_code");
        }
        Assert.True(await IsOfferedAsync());
        Assert.False(await IsOfferedAsync("--chat-only"));
        Assert.False(await IsOfferedAsync("--read-only"));

        var interactive = await f.RunWith("Check this route\n/quit\n", true, "chat", "--workspace", f.Workspace);
        Assert.True(interactive.Code == 0, interactive.Error);
        Assert.Contains(Assert.Single(f.Requests).Tools, tool => tool.Name == "execute_code");
        await f.Ok("-z", "Check this route", "--json", "--workspace", f.Workspace);
        Assert.DoesNotContain(f.Requests[^1].Tools, tool => tool.Name == "execute_code");

        await f.Ok("config", "set", "disabled-toolsets", "Terminal");
        Assert.False(await IsOfferedAsync());
        await f.Ok("config", "unset", "disabled-toolsets");
        await f.Ok("config", "set", "docker-image", "example/tools:dev");
        Assert.False(await IsOfferedAsync());
        await f.Ok("config", "unset", "docker-image");
        await f.Ok("config", "unset", "code");
        Assert.Null(f.Profile.Load().Code);
        Assert.False(await IsOfferedAsync());
        Assert.False(File.Exists(interpreter));
    }

    [Fact]
    public async Task InvalidCodeConfigurationCannotPersist()
    {
        using var f = new CliFixture();
        string interpreter = Path.Combine(f.Root, "synthetic-python.exe");
        foreach (var value in new[]
        {
            """{"interpreter":"python3"}""",
            JsonSerializer.Serialize(new { interpreter, timeoutSeconds = 0 }),
            JsonSerializer.Serialize(new { interpreter, maxToolCalls = 51 }),
            JsonSerializer.Serialize(new { interpreter, autoApprove = true }),
            "null"
        })
        {
            var result = await f.Run("config", "set", "code", value);
            Assert.Equal(2, result.Code);
            Assert.Null(f.Profile.Load().Code);
        }
        Assert.Empty(f.Requests);
    }
}
