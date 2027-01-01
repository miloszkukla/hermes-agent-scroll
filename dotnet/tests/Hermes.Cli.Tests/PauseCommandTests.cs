using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class PauseCommandTests
{
    [Fact]
    public async Task ControlsDoNotNeedWorkingSettingsOrAnInitializedDatabase()
    {
        using var f = new CliFixture();
        File.WriteAllText(f.Profile.SettingsPath, "broken");
        var paused = await f.Ok("pause", "--reason", "maintenance", "--json");
        Assert.True(paused.Json.GetProperty("profilePaused").GetBoolean());
        Assert.False(paused.Json.GetProperty("globalPaused").GetBoolean());
        Assert.True(paused.Json.GetProperty("paused").GetBoolean());
        Assert.Equal("maintenance", paused.Json.GetProperty("reason").GetString());
        Assert.True(paused.Json.GetProperty("engagedAt").TryGetDateTimeOffset(out _));
        Assert.Contains("maintenance", (await f.Ok("pause")).Out);
        Assert.Contains("maintenance", (await f.Ok("pause", "status")).Out);
        Assert.Contains("Hermes resumed", (await f.Ok("resume")).Out);
        Assert.Contains("not paused", (await f.Ok("resume")).Out);
        Assert.False(File.Exists(f.Profile.SessionsPath));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task HomeAndProfilePausesRemainIndependentAcrossInvocations()
    {
        using var f = new CliFixture();
        await f.Ok("pause", "--all", "--reason", "root maintenance");
        await f.Ok("pause", "-p", "other", "--reason", "profile maintenance");
        var both = await f.Ok("status", "-p", "other", "--json");
        Assert.True(both.Json.GetProperty("globalPaused").GetBoolean());
        Assert.True(both.Json.GetProperty("profilePaused").GetBoolean());
        Assert.Equal("profile maintenance", both.Json.GetProperty("reason").GetString());
        var first = await f.Ok("resume", "--all", "-p", "other", "--json");
        Assert.True(first.Json.GetProperty("paused").GetBoolean());
        Assert.False(first.Json.GetProperty("globalPaused").GetBoolean());
        Assert.False((await f.Ok("status", "--json")).Json.GetProperty("paused").GetBoolean());
        await f.Ok("pause", "--all", "--reason", "root maintenance");
        var second = await f.Ok("resume", "-p", "other");
        Assert.Contains("root maintenance", second.Out);
        Assert.Contains("resume --all", second.Out);
        Assert.True((await f.Ok("pause", "status", "--json")).Json.GetProperty("paused").GetBoolean());
        await f.Ok("resume", "--all");
        Assert.False((await f.Ok("status", "-p", "other", "--json")).Json.GetProperty("paused").GetBoolean());
    }

    [Theory]
    [InlineData("resume", "chat-id")]
    [InlineData("pause", "off")]
    [InlineData("pause", "--gateway")]
    [InlineData("pause", "--reason", "control\nline")]
    [InlineData("pause", "--reason", "hidden\u202etext")]
    [InlineData("resume", "--reason", "reason")]
    [InlineData("pause", "status", "--reason", "change")]
    [InlineData("pause", "--format", "stream-json")]
    public async Task InvalidControlsLeaveBothScopesUnchanged(params string[] args)
    {
        using var f = new CliFixture();
        await f.Ok("pause", "--reason", "original");
        var result = await f.Run(args);
        Assert.Equal(2, result.Code);
        var state = new DispatchPause(f.Profile).Read();
        Assert.Equal("original", state.Reason);
        Assert.False(state.GlobalPaused);
        Assert.True(state.ProfilePaused);
    }

    [Fact]
    public async Task SecretsAreMaskedAndOverlongReasonsAreRefused()
    {
        using var f = new CliFixture();
        Assert.Equal(2, (await f.Run("pause", "--reason", new string('x', 301))).Code);
        Assert.False(new DispatchPause(f.Profile).IsPaused);
        string reason = string.Concat(Enumerable.Repeat("🛠", 300));
        var state = await f.Ok("pause", "--reason", reason, "--json");
        Assert.Equal(reason, state.Json.GetProperty("reason").GetString());
        var hidden = await f.Ok("pause", "--reason", "token=synthetic-secret", "--json");
        Assert.DoesNotContain("synthetic-secret", hidden.Out);
        Assert.DoesNotContain("synthetic-secret", (await f.Ok("status")).Out);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("stream-json")]
    public async Task PausedOneShotHasAnEmptyFailureResultAndNoNewSession(string format)
    {
        using var f = new CliFixture();
        await f.Ok("pause", "--reason", "operator-private");
        var result = await f.Run("-z", "private prompt", "--format", format);
        Assert.Equal(1, result.Code);
        var row = Assert.Single(result.Lines);
        Assert.Equal("result", row.GetProperty("type").GetString());
        Assert.Equal(1, row.GetProperty("exit_code").GetInt32());
        Assert.Equal(0, row.GetProperty("tokens").GetProperty("total").GetInt32());
        Assert.False(row.TryGetProperty("session_id", out _));
        Assert.Contains("paused", row.GetProperty("error").GetString());
        Assert.DoesNotContain("private", result.Out + result.Error);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Fact]
    public async Task BatchReadsPauseBetweenItemsAndLeavesTheFirstTurnIntact()
    {
        using var f = new CliFixture();
        var pause = new DispatchPause(f.Profile);
        f.Answer = (_, _) =>
        {
            pause.Engage("operator-private");
            return Task.FromResult(new ChatMessage("assistant", "Completed"));
        };
        var result = await f.RunWith("first\n{\"id\":\"two\",\"prompt\":\"second\"}\n", false, "batch");
        Assert.Equal(1, result.Code);
        var rows = result.Lines;
        Assert.Equal(2, rows.Length);
        Assert.Equal("Completed", rows[0].GetProperty("text").GetString());
        Assert.Equal("two", rows[1].GetProperty("id").GetString());
        Assert.Contains("paused", rows[1].GetProperty("error").GetString());
        Assert.False(rows[1].TryGetProperty("session_id", out _));
        Assert.DoesNotContain("operator-private", result.Out + result.Error);
        Assert.Single(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Single(host.Store.List());
    }
}
