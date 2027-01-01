namespace Hermes.Application.Tests;

public sealed class ToolProgressTests
{
    [Fact]
    public void BareCommandCyclesFromAllAndLeavesFocusFromEffectiveOff()
    {
        var view = new ToolProgressDisplay();
        foreach (var expected in new[] { ToolProgressMode.Verbose, ToolProgressMode.Off, ToolProgressMode.New, ToolProgressMode.All })
        {
            var (next, message) = view.Choose("");
            Assert.Equal(expected, next.Mode);
            Assert.Contains("Logging is unchanged", message);
            view = next;
        }
        var focused = view.Choose("focus").Display;
        Assert.True(focused.Focus);
        Assert.Equal(ToolProgressMode.Off, focused.Mode);
        Assert.Equal(ToolProgressMode.All, focused.Level);
        Assert.Equal(new(ToolProgressMode.New), focused.Choose("").Display);
        Assert.Equal(new(ToolProgressMode.Off), focused.Choose("off").Display);
        Assert.Equal(new(ToolProgressMode.Verbose), focused.Choose("VERBOSE").Display);
    }

    [Theory]
    [InlineData("off", 0)]
    [InlineData("new", 3)]
    [InlineData("all", 4)]
    [InlineData("verbose", 4)]
    public void FocusCountsOnlySuppressedLinesAndRestoresThePriorMode(string mode, int expected)
    {
        var initial = new ToolProgressDisplay().Choose(mode).Display;
        var focused = initial.Choose("FOCUS   enabled").Display;
        Assert.True(focused.Focus);
        foreach (string value in new[] { "on", "enabled", "enable", "true", "1", "yes", "show", "status", "?" })
            Assert.Equal(focused, focused.Choose("focus " + value).Display);
        foreach (string value in new[] { "off", "disabled", "disable", "false", "0", "no", "toggle", "" })
            Assert.Equal(initial, focused.Choose("focus " + value).Display);
        string? last = null;
        int count = 0;
        foreach (string name in new[] { "read_file", "read_file", "search_files", "read_file" })
        {
            if (focused.WouldShow(name, last)) count++;
            last = name;
        }
        Assert.Equal(expected, count);
        Assert.Equal(count == 0, ToolProgressDisplay.HiddenSummary(count) == null);
    }

    [Theory]
    [InlineData("log")]
    [InlineData("status")]
    [InlineData("new extra")]
    [InlineData("focus on extra")]
    [InlineData("focus maybe")]
    [InlineData("focus\non")]
    public void BadControlsNeverEchoInputOrChangeState(string argument)
    {
        var view = new ToolProgressDisplay(ToolProgressMode.New, true);
        Assert.Equal(ToolProgressDisplay.Usage, Assert.Throws<ArgumentException>(() => view.Choose(argument)).Message);
        Assert.Equal(new(ToolProgressMode.New, true), view);
    }

    [Fact]
    public void SavingFocusMergesKnownSettingsAndPreservesAnUnrecognizedFile()
    {
        var root = Directory.CreateTempSubdirectory("hermes-display-");
        try
        {
            var profile = new Profile(root.FullName);
            var file = Path.Combine(profile.Home, "display.json");
            DisplayPreferences.SetTimestamps(profile, false);
            var old = DisplayPreferences.SetSkin(profile, TerminalSkin.Slate);
            Assert.Equal(old with { FocusView = true }, DisplayPreferences.SetFocus(profile, true));
            Assert.Equal(old with { Battery = true, FocusView = true }, DisplayPreferences.SetBattery(profile, true));
            Assert.False(DisplayPreferences.Read(new Profile(root.FullName, "other")).FocusView);
            Assert.Equal(old with { Battery = true }, DisplayPreferences.SetFocus(profile, false));
            string unknown = """{"future":"untouched","skin":"ares"}""";
            File.WriteAllText(file, unknown);
            Assert.Throws<InvalidDataException>(() => DisplayPreferences.SetFocus(profile, true));
            Assert.Equal(unknown, File.ReadAllText(file));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("read_file", "read_file")]
    [InlineData("user-secret", "tool")]
    [InlineData("mcp__user-secret__list", "MCP tool")]
    [InlineData("kanban_\nuser-secret", "kanban")]
    [InlineData("a2a_user-secret", "A2A tool")]
    public void ProgressNeverEchoesArbitraryNames(string name, string expected)
    {
        Assert.Equal(expected, ToolProgressDisplay.Name(name));
        Assert.Equal($"{expected} · error · 123 ms", ToolProgressDisplay.Result(name, true, 123));
        Assert.Equal($"{expected} · completed", ToolProgressDisplay.Result(name, false, null));
    }
}
