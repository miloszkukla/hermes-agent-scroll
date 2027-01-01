using System.Globalization;
using System.Text.Json;

namespace Hermes.Application.Tests;

public sealed class DisplayPreferencesTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("hermes-display-");
    private readonly Profile _profile;
    private string Settings => Path.Combine(_profile.Home, "display.json");

    public DisplayPreferencesTests() => _profile = new Profile(_root.FullName);
    public void Dispose() => _root.Delete(true);

    [Fact]
    public void ReadingDefaultsCreatesNoFileAndKeepsClientTimestampChoiceUnset()
    {
        var current = DisplayPreferences.Read(_profile);
        Assert.Null(current.Timestamps);
        Assert.Null(current.Skin);
        Assert.False(current.Battery);
        Assert.Equal(BusyIndicator.Kaomoji, current.Indicator);
        Assert.Empty(Directory.GetFiles(_profile.Home));
    }

    [Fact]
    public void UpdatesMergeAcrossClientsAndDoNotModifyProviderSettings()
    {
        const string unrelated = """{"model":"kept","other":"unknown text"}""";
        File.WriteAllText(_profile.SettingsPath, unrelated);
        var other = new Profile(_root.FullName);
        var separate = new Profile(_root.FullName, "second");
        Assert.True(DisplayPreferences.SetTimestamps(_profile, true).Timestamps);
        DisplayPreferences.SetIndicator(other, BusyIndicator.Unicode);
        DisplayPreferences.SetBattery(_profile, true);
        Assert.Equal(new DisplayPreferences(true, BusyIndicator.Unicode, true), DisplayPreferences.Read(other));
        Assert.False(DisplayPreferences.SetTimestamps(other, false).Timestamps);
        Assert.Equal(new DisplayPreferences(false, BusyIndicator.Unicode, true), DisplayPreferences.Read(_profile));
        Assert.Equal(new DisplayPreferences(), DisplayPreferences.Read(separate));
        Assert.Equal(unrelated, File.ReadAllText(_profile.SettingsPath));
        using var file = JsonDocument.Parse(File.ReadAllBytes(Settings));
        Assert.Equal(["battery", "indicator", "timestamps"],
            file.RootElement.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.Equal("unicode", file.RootElement.GetProperty("indicator").GetString());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Settings));
    }

    [Theory]
    [InlineData(BusyIndicator.Ascii)]
    [InlineData(BusyIndicator.Emoji)]
    [InlineData(BusyIndicator.Kaomoji)]
    [InlineData(BusyIndicator.Unicode)]
    public void UpdatingIndicatorDoesNotForceTimestamps(BusyIndicator style)
    {
        DisplayPreferences.SetIndicator(_profile, style);
        Assert.Equal(new DisplayPreferences(null, style), DisplayPreferences.Read(_profile));
        Assert.Throws<ArgumentOutOfRangeException>(() => DisplayPreferences.SetIndicator(_profile, (BusyIndicator)17));
    }

    [Theory]
    [InlineData(TerminalSkin.Default, "default")]
    [InlineData(TerminalSkin.Ares, "ares")]
    [InlineData(TerminalSkin.Mono, "mono")]
    [InlineData(TerminalSkin.Slate, "slate")]
    [InlineData(TerminalSkin.Daylight, "daylight")]
    [InlineData(TerminalSkin.WarmLightmode, "warm-lightmode")]
    [InlineData(TerminalSkin.Poseidon, "poseidon")]
    [InlineData(TerminalSkin.Sisyphus, "sisyphus")]
    [InlineData(TerminalSkin.Charizard, "charizard")]
    public void TerminalSkinNamesRoundTripWithoutChangingOtherClientsSettings(TerminalSkin skin, string name)
    {
        File.WriteAllText(Settings, """{"timestamps":false,"indicator":"ascii","battery":true}""");
        var old = new DisplayPreferences(false, BusyIndicator.Ascii, true);
        Assert.Equal(old, DisplayPreferences.Read(_profile));
        var other = new Profile(_root.FullName);
        Assert.Equal(old with { Skin = skin }, DisplayPreferences.SetSkin(_profile, skin));
        DisplayPreferences.SetTimestamps(other, true);
        Assert.Equal(old with { Skin = skin, Timestamps = true }, DisplayPreferences.Read(_profile));
        Assert.Null(DisplayPreferences.Read(new Profile(_root.FullName, "other")).Skin);
        Assert.Throws<ArgumentOutOfRangeException>(() => DisplayPreferences.SetSkin(other, (TerminalSkin)100));
        using var file = JsonDocument.Parse(File.ReadAllBytes(Settings));
        Assert.Equal(name, file.RootElement.GetProperty("skin").GetString());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"timestamps":true,"timestamps":false}""")]
    [InlineData("""{"timestamps":"sensitive-fake-prompt"}""")]
    [InlineData("""{"indicator":2}""")]
    [InlineData("""{"indicator":"sensitive-fake-prompt"}""")]
    [InlineData("""{"skin":"mono","skin":"ares"}""")]
    [InlineData("""{"skin":"ares, mono"}""")]
    [InlineData("""{"skin":3}""")]
    [InlineData("""{"skin":"\u001b[0msensitive-fake-prompt"}""")]
    [InlineData("""{"skin":{"prompt":"sensitive-fake-prompt"}}""")]
    [InlineData("""{"prompt":"sensitive-fake-prompt"}""")]
    public void UnrecognizedSettingsAreNeitherEchoedNorRewritten(string invalid)
    {
        File.WriteAllText(Settings, invalid);
        var error = Assert.Throws<InvalidDataException>(() => DisplayPreferences.Read(_profile));
        Assert.DoesNotContain("sensitive-fake-prompt", error.ToString());
        Assert.Throws<InvalidDataException>(() => DisplayPreferences.SetTimestamps(_profile, false));
        Assert.Throws<InvalidDataException>(() => DisplayPreferences.SetSkin(_profile, TerminalSkin.Slate));
        Assert.Equal(invalid, File.ReadAllText(Settings));
    }

    [Fact]
    public void OversizedFilesAndLinkedTargetsAreLeftAlone()
    {
        string oversized = "{}" + new string(' ', 1024);
        File.WriteAllText(Settings, oversized);
        Assert.ThrowsAny<IOException>(() => DisplayPreferences.Read(_profile));
        Assert.Equal(oversized, File.ReadAllText(Settings));
        if (OperatingSystem.IsWindows()) return;
        File.Delete(Settings);
        string external = Path.Combine(_root.FullName, "other.json");
        File.WriteAllText(external, "{}");
        File.CreateSymbolicLink(Settings, external);
        Assert.ThrowsAny<UnauthorizedAccessException>(() => DisplayPreferences.SetTimestamps(_profile, true));
        Assert.Equal("{}", File.ReadAllText(external));
    }

    [Fact]
    public void ACompetingWriterLeavesPreferencesIntact()
    {
        DisplayPreferences.SetTimestamps(_profile, false);
        using var held = new FileStream(Path.Combine(_profile.Home, "display.lock"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.ThrowsAny<IOException>(() => DisplayPreferences.SetTimestamps(_profile, true));
        Assert.False(DisplayPreferences.Read(_profile).Timestamps);
    }

    [Fact]
    public void HistoryFormatsTheActualStoredInstantOrLeavesItEmpty()
    {
        Assert.Empty(DisplayPreferences.MessageTime(null));
        Assert.Empty(DisplayPreferences.MessageTime(DateTimeOffset.MinValue));
        Assert.Empty(DisplayPreferences.MessageTime(DateTimeOffset.UnixEpoch));
        var stored = new DateTimeOffset(2020, 3, 5, 23, 55, 58, TimeSpan.FromHours(-8));
        string expected = stored.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        Assert.Equal($"[{expected}]", DisplayPreferences.MessageTime(stored));
        Assert.Equal($"[{expected}]", DisplayPreferences.MessageTime(stored.ToUniversalTime()));
    }
}
