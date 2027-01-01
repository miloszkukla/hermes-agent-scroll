namespace Hermes.Cli.Tests;

public sealed class PluginInventoryTests
{
    private static void Seed(string home, string name)
    {
        var folder = Directory.CreateDirectory(Path.Combine(home, "plugins", "hidden-directory")).FullName;
        File.WriteAllText(Path.Combine(folder, "plugin.yaml"),
            $"name: {name}\nversion: 1.10\nauthor: sensitive-source\ndescription: hidden-description");
        File.WriteAllText(Path.Combine(home, "config.yaml"), $"plugins: {{enabled: [{name}]}}\nsecret: hidden-password");
    }

    [Fact]
    public async Task ShellReadsOnlyTheRequestedHomeWithoutStartingAHostOrCreatingAProfile()
    {
        using var f = new CliFixture();
        Seed(f.Profile.Home, "local-example");
        Seed(f.Workspace, "external-example");
        var local = await f.Ok("plugins");
        Assert.Contains("local-example    1.10    enabled", local.Out);
        Assert.Contains("cannot load or run", local.Out);
        Assert.DoesNotContain("external-example", local.Out);
        var external = await f.Ok("plugins", "list", "--source-home", f.Workspace, "--json");
        Assert.True(external.Json.GetProperty("external").GetBoolean());
        var row = Assert.Single(external.Json.GetProperty("plugins").EnumerateArray());
        Assert.Equal("external-example", row.GetProperty("name").GetString());
        Assert.Equal("1.10", row.GetProperty("version").GetString());
        Assert.Equal("enabled", row.GetProperty("status").GetString());
        Assert.False(row.GetProperty("active").GetBoolean());
        Assert.False(row.GetProperty("compatible").GetBoolean());
        Assert.DoesNotContain("local-example", external.Out);
        foreach (string value in new[] { "hidden-", "sensitive-source", f.Root })
            Assert.DoesNotContain(value, external.Out + local.Out + external.Error + local.Error);
        var absent = await f.Ok("plugins", "-p", "scratch", "--json");
        Assert.Empty(absent.Json.GetProperty("plugins").EnumerateArray());
        Assert.False(Directory.Exists(Path.Combine(f.Root, "profiles", "scratch")));
        Assert.False(File.Exists(f.Profile.SessionsPath));
        Assert.False(File.Exists(Path.Combine(f.Workspace, "conversations.db")));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task UnknownSettingsAndMutationCommandsFailLocallyWithoutEchoingTheSource()
    {
        using var f = new CliFixture();
        string source = Path.Combine(f.Root, "missing-private-source");
        foreach (var run in new[]
        {
            await f.Run("plugins", "install", source),
            await f.Run("plugins", "update", "--yes"),
            await f.Run("plugins", "list", "all"),
            await f.Run("plugins", "enable", "test"),
            await f.Run("plugins", "--source-home", source),
            await f.Run("plugins", "--source-home="),
            await f.Run("plugins", "--source-home", source, "--source-home", source),
            await f.Run("chat", "--source-home", source),
            await f.Run("plugins", "--workspace", source),
        })
        {
            Assert.NotEqual(0, run.Code);
            Assert.DoesNotContain(source, run.Out + run.Error);
        }
        Assert.False(Directory.Exists(source));
        Assert.False(File.Exists(f.Profile.SessionsPath));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task InteractiveCommandOnlyShowsCurrentProfileAndNeverForwardsInspectionToTheModel()
    {
        using var f = new CliFixture();
        Seed(f.Profile.Home, "local-example");
        Seed(f.Workspace, "external-example");
        var result = await f.RunWith($"/plugins --source-home {f.Workspace}\n/plugins\n/quit\n", true, "chat");
        Assert.Equal(0, result.Code);
        Assert.Contains("without arguments", result.Error);
        Assert.Contains("local-example    1.10    enabled", result.Out);
        Assert.DoesNotContain("external-example", result.Out + result.Error);
        Assert.DoesNotContain(f.Workspace, result.Error);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/plugins")]
    [InlineData("  /PLUGINS --source-home private")]
    [InlineData("/q /plugins")]
    [InlineData("/s /plugins")]
    public async Task ReadOnlyCommandIsNotAQueuedRemoteOrAutomatedPrompt(string line)
    {
        using var f = new CliFixture();
        Seed(f.Profile.Home, "local-example");
        Assert.True(CliApplication.IsWriteControl(line));
        Assert.True(TerminalEditor.IsPrivateCommand(line));
        foreach (var run in new[]
        {
            await f.Run("chat", "-z", line, "--yes"),
            await f.RunWith(line + "\n", false, "chat", "--yes"),
            await f.RunWith(line + "\n", false, "batch")
        })
        {
            Assert.NotEqual(0, run.Code);
            Assert.DoesNotContain("local-example", run.Out + run.Error);
        }
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task PrivateOnlyCatalogAndScopeSurviveReplayAttempts()
    {
        Assert.Contains(TerminalCatalog.BuiltIns(TerminalSurface.Private), item => item.Name == "/plugins");
        foreach (var surface in new[] { TerminalSurface.Connected, TerminalSurface.Local })
            Assert.DoesNotContain(TerminalCatalog.BuiltIns(surface), item => item.Name == "/plugins");
        using var f = new CliFixture();
        using var host = new Hermes.Application.AgentHost(f.Profile, f.CreateProvider);
        Seed(f.Profile.Home, "local-example");
        var shared = host.Store.Create("Shared", f.Workspace, apiManaged: true);
        var denied = await f.RunWith("/plugins\n/quit\n", true, "chat", "-r", shared.Id);
        Assert.DoesNotContain("local-example", denied.Out + denied.Error);
        Assert.Empty(host.Store.Messages(shared.Id));
        var chat = host.Store.Create("Chat", f.Workspace);
        host.Store.Append(chat.Id, new("user", "/plugins"));
        host.Store.EnqueueInput(chat.Id, "/plugins", []);
        var replay = await f.RunWith("/retry\n/q drain\n/quit\n", true, "chat", "-r", chat.Id, "--yes");
        Assert.Contains("Use /plugins without arguments", replay.Error);
        Assert.Equal("/plugins", Assert.Single(host.Store.QueuedInputs(chat.Id)).Text);
        Assert.Empty(f.Requests);
    }
}
