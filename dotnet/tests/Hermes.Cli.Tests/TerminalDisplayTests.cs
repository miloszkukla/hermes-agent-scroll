using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class TerminalDisplayTests
{
    private static readonly DateTimeOffset Now = new(2025, 6, 8, 21, 14, 57, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task<CliResult> Run(CliFixture fixture, string lines, Func<int?>? read = null,
        params string[] options)
    {
        using var input = new StringReader(lines);
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var app = new CliApplication(input, output, diagnostics, true, fixture.CreateProvider)
        {
            GetApiKey = () => fixture.ApiKey, DisplayClock = new Clock(), BatteryPercent = read
        };
        int code = await app.RunAsync(["--home", fixture.Root, "chat", .. options], fixture.Token);
        return new(code, output.ToString(), diagnostics.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimestampsAreLiveOncePerMessageWithoutEnteringRequestsOrHistory(bool noStream)
    {
        using var f = new CliFixture();
        string file = File.ReadAllText(f.Profile.SettingsPath);
        var run = await Run(f, "/ts status\n/ts\none\n/timestamps disable\ntwo\n/quit\n",
            options: noStream ? ["--no-stream"] : []);
        Assert.True(run.Code == 0, run.Error);
        string now = DisplayPreferences.MessageTime(Now);
        Assert.Contains("timestamps off for this profile", run.Out);
        Assert.Contains("timestamps on for this profile", run.Out);
        Assert.Contains($"assistant {now} › Hello λ", run.Out);
        Assert.Equal(1, run.Out.Split(now).Length - 1);
        Assert.Contains($"user {now}", run.Error);
        Assert.Equal(1, run.Error.Split(now).Length - 1);
        Assert.Equal(2, f.Requests.Count);
        Assert.Equal("one", f.Requests[0].Messages[^1].Content);
        Assert.Equal("two", f.Requests[1].Messages[^1].Content);
        Assert.DoesNotContain(f.Requests[1].Messages, m => m.Content.Contains(now));
        Assert.False(DisplayPreferences.Read(f.Profile).Timestamps);
        Assert.Equal(file, File.ReadAllText(f.Profile.SettingsPath));
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var rows = host.Store.Messages(Assert.Single(host.Store.List()).Id);
        Assert.Equal(["one", "Hello λ", "two", "Hello λ"],
            rows.Where(m => m.Role is "user" or "assistant").Select(m => m.Content));
    }

    [Fact]
    public async Task ResumeAndHistoryUseRecordedInstantsAndNeverInventAClock()
    {
        using var f = new CliFixture();
        DisplayPreferences.SetTimestamps(f.Profile, true);
        var stored = Now.AddHours(-7);
        string id;
        using (var host = new AgentHost(f.Profile, f.CreateProvider))
        {
            id = host.Sessions.NewInteractive("Stored", f.Workspace).Id;
            host.Store.Append(id, new("user", "original", Timestamp: stored));
            host.Store.Append(id, new("assistant", "reply", Timestamp: stored.AddMinutes(2)));
            host.Store.Append(id, new("user", "unknown", Timestamp: DateTimeOffset.UnixEpoch));
            host.Store.Append(id, new("tool", "value", ToolName: "read_file", Timestamp: stored));
        }
        var run = await Run(f, "/history\n/quit\n", null, "--resume", id);
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(2, run.Out.Split($"user {DisplayPreferences.MessageTime(stored)} › original").Length - 1);
        Assert.Equal(2, run.Out.Split($"assistant {DisplayPreferences.MessageTime(stored.AddMinutes(2))} › reply").Length - 1);
        Assert.Equal(2, run.Out.Split("user › unknown").Length - 1);
        Assert.DoesNotContain("tool [", run.Out);
        Assert.DoesNotContain(DisplayPreferences.MessageTime(Now), run.Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task SettingsDoNotAffectScriptedInputOneShotJsonOrStreamJson()
    {
        using var f = new CliFixture();
        DisplayPreferences.SetTimestamps(f.Profile, true);
        var redirect = await f.RunWith("/ts off\n/sb indicator emoji\nfrom pipe\n/quit\n", false, "--interactive");
        Assert.Contains("interactive text terminal", redirect.Error);
        Assert.Equal(new DisplayPreferences(true), DisplayPreferences.Read(f.Profile));
        Assert.Equal("Hello λ", redirect.Out.Trim());
        var plain = await f.Ok("-z", "one-shot");
        Assert.Equal("Hello λ", plain.Out.Trim());
        var json = await f.Ok("-z", "json", "--json");
        var stream = await f.Ok("-z", "stream", "--format", "stream-json");
        Assert.Equal("Hello λ", json.Json.GetProperty("text").GetString());
        var chunks = stream.Lines.Where(row => row.GetProperty("type").GetString() == "text");
        Assert.Equal("Hello λ", string.Concat(chunks.Select(row => row.GetProperty("text").GetString())));
        Assert.All(new[] { plain, redirect, json, stream }, result =>
        {
            Assert.DoesNotContain("assistant [", result.Out);
            Assert.DoesNotContain(" Working", result.Error);
            Assert.DoesNotContain('\u001b', result.Out + result.Error);
        });
    }

    [Theory]
    [InlineData("ascii", BusyIndicator.Ascii, "[...]")]
    [InlineData("emoji", BusyIndicator.Emoji, "🤖")]
    [InlineData("unicode", BusyIndicator.Unicode, "⠿")]
    [InlineData("kaomoji", BusyIndicator.Kaomoji, "(•‿•)")]
    public async Task IndicatorPersistsAndBarToggleOnlyAffectsTheCurrentTerminal(string value, BusyIndicator style, string mark)
    {
        using var f = new CliFixture();
        var first = await Run(f, $"/sb indicator {value}\n/sb\n/statusbar status\n/quit\n");
        Assert.Contains("Busy indicator " + value, first.Out);
        Assert.Contains(mark, first.Out);
        Assert.Contains("Status bar off for this terminal", first.Out);
        var next = await Run(f, "/statusbar indicator\n/sb status\n/quit\n");
        Assert.Contains("Busy indicator " + value, next.Out);
        Assert.Contains("Status bar on for this terminal", next.Out);
        var settings = DisplayPreferences.Read(f.Profile);
        Assert.Equal(style, settings.Indicator);
        Assert.Null(settings.Timestamps);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task BatteryReportsLocalPercentAndUnavailableWithoutChangingTimestamps()
    {
        using var f = new CliFixture();
        var first = await Run(f, "/sb battery status\n/sb battery on\n/quit\n", () => null);
        Assert.Contains("Local battery unavailable", first.Out);
        Assert.Contains("Battery display on", first.Out);
        var next = await Run(f, "/statusbar battery show\n/statusbar battery off\n/quit\n", () => 53);
        Assert.Contains("Local battery 53%", next.Out);
        Assert.Contains("Battery display off", next.Out);
        Assert.Equal(new DisplayPreferences(), DisplayPreferences.Read(f.Profile));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task UnsupportedTextIsNeverPersistedOrExecuted()
    {
        using var f = new CliFixture();
        var fail = await Run(f, "/ts private-value\n/sb unknown\n/statusbar battery private-value\n/sb indicator 1\n/quit\n");
        Assert.Contains("Use /timestamps", fail.Error);
        Assert.Contains("Use /statusbar battery", fail.Error);
        Assert.Contains("Use /statusbar indicator", fail.Error);
        Assert.DoesNotContain("private-value", fail.Out + fail.Error);
        Assert.False(File.Exists(Path.Combine(f.Profile.Home, "display.json")));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RetiredShortcutsOnlyExplainTheirReplacements()
    {
        using var f = new CliFixture();
        var result = await Run(f, "/battery on\n/indicator emoji\n/quit\n");
        Assert.Contains("Use /statusbar battery", result.Error);
        Assert.Contains("Use /statusbar indicator", result.Error);
        Assert.False(File.Exists(Path.Combine(f.Profile.Home, "display.json")));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task CorruptDisplayFlagsDoNotPreventNormalChatOrGetOverwritten()
    {
        using var f = new CliFixture();
        string path = Path.Combine(f.Profile.Home, "display.json");
        const string data = """{"timestamps":"sensitive-fake-prompt"}""";
        File.WriteAllText(path, data);
        var run = await Run(f, "/ts on\nactual message\n/quit\n");
        Assert.Contains("Display preferences unavailable", run.Error);
        Assert.Contains("Display settings unchanged", run.Error);
        Assert.DoesNotContain("sensitive-fake-prompt", run.Out + run.Error);
        Assert.Equal("Hello λ", run.Out.Trim());
        Assert.Equal(data, File.ReadAllText(path));
    }
}
