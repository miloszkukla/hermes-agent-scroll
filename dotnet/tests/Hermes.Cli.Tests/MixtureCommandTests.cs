using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class MixtureCommandTests
{
    private static string[] Fields(string first = "https://first.invalid/v1", string key = "", bool third = false)
    {
        var lines = new List<string>
        {
            third ? "3" : "2",
            "chat", first, "first", key,
            "anthropic", "https://second.invalid", "second", ""
        };
        if (third) lines.AddRange(["responses", "http://127.0.0.1:2345/v1", "third", ""]);
        lines.AddRange(["responses", "https://aggregate.invalid/v1", "aggregate", ""]);
        return lines.ToArray();
    }

    private static string Input(string decision, string first = "https://first.invalid/v1", string key = "", bool third = false) =>
        string.Join('\n', Fields(first, key, third).Append(decision)) + "\n";

    [Fact]
    public async Task SetupAndClearShowEveryRouteAndAlwaysRequireLiveConsent()
    {
        using var f = new CliFixture();
        string profile = File.ReadAllText(f.Profile.SettingsPath);
        var absent = await f.Ok("moa", "status", "--json");
        Assert.False(absent.Json.GetProperty("configured").GetBoolean());
        var decline = await f.RunWith(Input("n"), true, "moa", "setup", "--yes");
        Assert.NotEqual(0, decline.Code);
        Assert.Contains("save_moa", decline.Error);
        Assert.Contains("https://first.invalid/v1", decline.Error);
        Assert.Contains("https://second.invalid", decline.Error);
        Assert.Contains("https://aggregate.invalid/v1", decline.Error);
        Assert.Contains("Allow once?", decline.Error);
        Assert.False(File.Exists(Path.Combine(f.Profile.Home, "moa.json")));
        string variable = "HERMES_CLI_TEST_" + Guid.NewGuid().ToString("N");
        string key = "temporary-synthetic-mixture-key";
        try
        {
            Environment.SetEnvironmentVariable(variable, key);
            var accept = await f.RunWith(Input("y", key: variable, third: true), true, "moa", "setup", "--yes");
            Assert.True(accept.Code == 0, accept.Error);
            Assert.Contains("Advisor 3", accept.Error);
            Assert.Contains("http://127.0.0.1:2345/v1", accept.Error);
            Assert.Contains(variable, accept.Error);
            Assert.DoesNotContain(key, accept.Out + accept.Error);
            Assert.DoesNotContain(key, File.ReadAllText(Path.Combine(f.Profile.Home, "moa.json")));
            var saved = await f.Ok("moa", "status", "--format", "json");
            Assert.True(saved.Json.GetProperty("configured").GetBoolean());
            Assert.Equal("third", saved.Json.GetProperty("preset").GetProperty("third").GetProperty("model").GetString());
            Assert.DoesNotContain(key, saved.Out);
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
        var status = await f.Ok("moa");
        Assert.Contains("Advisor 3", status.Out);
        Assert.Contains("Aggregator", status.Out);
        var other = await f.Ok("moa", "status", "--profile", "unrelated");
        Assert.DoesNotContain("first.invalid", other.Out);
        var unchanged = await f.RunWith("\n", true, "moa", "clear", "--yes");
        Assert.NotEqual(0, unchanged.Code);
        Assert.Contains("clear_moa", unchanged.Error);
        Assert.Contains(variable, unchanged.Error);
        var removed = await f.RunWith("y\n", true, "moa", "clear");
        Assert.True(removed.Code == 0, removed.Error);
        Assert.False(File.Exists(Path.Combine(f.Profile.Home, "moa.json")));
        Assert.Equal(profile, File.ReadAllText(f.Profile.SettingsPath));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("setup")]
    [InlineData("clear")]
    public async Task UnattendedChangesAndForeignFlagsAreRefused(string action)
    {
        using var f = new CliFixture();
        var unattended = await f.RunWith(Input("yes"), false, "moa", action, "--yes");
        Assert.NotEqual(0, unattended.Code);
        Assert.Contains("interactive private terminal", unattended.Error);
        foreach (var flag in new[] { "--json", "--gateway", "--apply", "--access=ask", "--attach=foo" })
        {
            var run = await f.RunWith(Input("yes"), true, "moa", action, flag);
            Assert.NotEqual(0, run.Code);
            Assert.DoesNotContain("Allow once?", run.Error);
        }
        Assert.False(File.Exists(Path.Combine(f.Profile.Home, "moa.json")));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/cancel\n")]
    [InlineData("3\nresponses\n/cancel\n")]
    [InlineData("4\n")]
    [InlineData("2\n\n")]
    [InlineData("2\nchat\n")]
    [InlineData("2\nresponses\n\n")]
    public async Task MissingFieldsNeverFallBackToTheOrdinaryModel(string lines)
    {
        using var f = new CliFixture();
        var result = await f.RunWith(lines, true, "moa", "setup");
        Assert.NotEqual(0, result.Code);
        Assert.DoesNotContain("Allow once?", result.Error);
        Assert.False(File.Exists(Path.Combine(f.Profile.Home, "moa.json")));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("https://first.invalid/v1?access_key=hidden-fixture", "")]
    [InlineData("https://hidden-fixture@first.invalid/v1", "")]
    [InlineData("https://first.invalid/v1", "KEY=hidden-fixture")]
    [InlineData("https://first.invalid/v1", "sk-hidden-fixture-secret")]
    public async Task CredentialsAndQueryValuesAreNeverEchoedOrWritten(string url, string variable)
    {
        using var f = new CliFixture();
        var result = await f.RunWith(Input("y", url, variable), true, "moa", "setup", "--yes");
        Assert.NotEqual(0, result.Code);
        Assert.DoesNotContain("Allow once?", result.Error);
        Assert.DoesNotContain("hidden-fixture", result.Out + result.Error);
        Assert.False(File.Exists(Path.Combine(f.Profile.Home, "moa.json")));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task TheReviewedPresetCannotBeReplacedDuringConfirmation()
    {
        using var f = new CliFixture();
        var accept = await f.RunWith(Input("y"), true, "moa", "setup");
        Assert.True(accept.Code == 0, accept.Error);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var run = f.App(terminal.Input, output, terminal, true).RunAsync(["--home", f.Root, "moa", "clear", "--yes"], f.Token);
        Assert.Contains("https://first.invalid/v1", await terminal.ExpectAsync("Allow once?"));
        string path = Path.Combine(f.Profile.Home, "moa.json");
        string original = File.ReadAllText(path);
        Profile.WriteAtomic(path, original);
        terminal.Send("yes");
        Assert.NotEqual(0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Empty(f.Requests);
    }
}
