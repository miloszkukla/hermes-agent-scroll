namespace Hermes.Application.Tests;

public sealed class ReadingPreferencesTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesReading-");
    public void Dispose() => _root.Delete(true);

    [Fact]
    public void ReadingPreferencesFollowTheLocalHomeAndLeaveAgentAndDisplaySettingsAlone()
    {
        var first = new Profile(_root.FullName);
        var second = new Profile(_root.FullName, "second");
        var independent = new Profile(Path.Combine(_root.FullName, "other"));
        var initial = ReadingPreferences.Read(first);
        Assert.Equal(new ReadingPreferences(110, SessionDensity.Compact), initial);
        Assert.False(File.Exists(Path.Combine(first.Root, "reading.json")));
        first.Save(new Preferences { Model = "local-model", ChatTextSize = 17 });
        var settings = File.ReadAllBytes(first.SettingsPath);
        var display = DisplayPreferences.SetFocus(first, true);
        var updated = new ReadingPreferences(175, SessionDensity.Detailed);
        updated.Save(first, initial);
        Assert.Equal(updated, ReadingPreferences.Read(second));
        Assert.Equal(initial, ReadingPreferences.Read(independent));
        Assert.Throws<IOException>(() => initial.Step(1).Save(second, initial));
        Assert.Equal(updated, ReadingPreferences.Read(first));
        Assert.Equal(settings, File.ReadAllBytes(first.SettingsPath));
        Assert.Equal(display, DisplayPreferences.Read(first));
        Assert.False(File.Exists(second.SettingsPath));
    }

    [Fact]
    public void ReadingPresetsClampAndResetWithoutTouchingDensity()
    {
        var value = new ReadingPreferences(90, SessionDensity.Comfortable);
        Assert.Equal(value, value.Step(-1));
        foreach (var expected in new[] { 100, 110, 125, 150, 175, 175, 175 })
        {
            value = value.Step(1);
            Assert.Equal(new ReadingPreferences(expected, SessionDensity.Comfortable), value);
        }
        Assert.Equal(new ReadingPreferences(110, SessionDensity.Comfortable), value.Step(0));
        Assert.Equal(150, value.Step(-1).Scale);
        var profile = new Profile(_root.FullName);
        Assert.Throws<ArgumentException>(() => new ReadingPreferences(111).Save(profile, new()));
        Assert.Throws<ArgumentException>(() => new ReadingPreferences(110, (SessionDensity)9).Save(profile, new()));
    }

    [Theory]
    [InlineData("""{"scale":101}""")]
    [InlineData("""{"scale":"110"}""")]
    [InlineData("""{"scale":110,"scale":150}""")]
    [InlineData("""{"density":1}""")]
    [InlineData("""{"density":"tiny"}""")]
    [InlineData("""{"future":true}""")]
    [InlineData("null")]
    public void InvalidOrFutureReadingFilesStayUntouched(string json)
    {
        var profile = new Profile(_root.FullName);
        var file = Path.Combine(profile.Root, "reading.json");
        File.WriteAllText(file, json);
        Assert.Throws<InvalidDataException>(() => ReadingPreferences.Read(profile));
        Assert.Throws<InvalidDataException>(() => new ReadingPreferences(90).Save(profile, new()));
        Assert.Equal(json, File.ReadAllText(file));
    }

    [Fact]
    public void ReadingSettingsNeverFollowSymbolicLinks()
    {
        if (OperatingSystem.IsWindows()) return;
        var profile = new Profile(_root.FullName);
        string path = Path.Combine(profile.Root, "reading.json");
        string target = Path.Combine(profile.Root, "other.json");
        File.WriteAllText(target, "{}");
        File.CreateSymbolicLink(path, target);
        Assert.Throws<UnauthorizedAccessException>(() => ReadingPreferences.Read(profile));
        Assert.Throws<UnauthorizedAccessException>(() => new ReadingPreferences(90).Save(profile, new()));
        Assert.Equal("{}", File.ReadAllText(target));
        Assert.Equal(target, new FileInfo(path).LinkTarget);
    }
}
