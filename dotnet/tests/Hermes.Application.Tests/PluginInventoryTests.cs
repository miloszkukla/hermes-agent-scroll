using System.Runtime.InteropServices;
using System.Text.Json;

namespace Hermes.Application.Tests;

public sealed class PluginInventoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hermes-plugin-inventory-").FullName;
    private readonly Profile _profile;
    private readonly AgentHost _host;
    private string Source => Path.Combine(_root, "private-source");
    private CancellationToken Token => TestContext.Current.CancellationToken;

    public PluginInventoryTests()
    {
        _profile = new Profile(_root);
        _host = new AgentHost(_profile, _ => throw new InvalidOperationException("Unexpected provider."));
    }

    private static string Write(string home, string path, string value)
    {
        string file = Path.Combine(home, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, value);
        return file;
    }

    private string Manifest(string path, string text) => Write(Source, $"plugins/{path}/plugin.yaml", text);

    [Fact]
    public void CurrentProfileAndExplicitOriginalHomeAreDisjointReadOnlyInventories()
    {
        Write(_profile.Home, "plugins/native/plugin.yml", "name: native\nversion: 1.10");
        Write(new Profile(_root, "other").Home, "plugins/other/plugin.yaml", "name: other");
        Write(_profile.Home, ".hermes/plugins/project/plugin.yaml", "name: project");
        Manifest("folder-private", "name: external\nversion: 1.2.0\nauthor: author-private\ndescription: hidden-description");
        Write(Source, "plugins/folder-private/__init__.py", "raise RuntimeError('do not load')");
        Write(Source, "plugins/folder-private/.hermes-source.json", """{"url":"metadata-private"}""");
        Write(Source, ".env", "TOKEN=env-private");
        Write(Source, "config.yaml", "api_key: config-private\nplugins:\n  enabled: [external]\n  disabled: []");
        var before = Snapshot(Source);
        var local = _host.InspectPlugins(token: Token);
        Assert.False(local.External);
        Assert.Equal(new PluginEntry("native", "1.10", "not enabled"), Assert.Single(local.Plugins));
        var external = _host.InspectPlugins(Source, Token);
        Assert.True(external.External);
        var entry = Assert.Single(external.Plugins);
        Assert.Equal(new PluginEntry("external", "1.2.0", "enabled"), entry);
        Assert.False(entry.Compatible);
        Assert.False(entry.Active);
        Assert.Contains("cannot load or run", external.RuntimeNotice);
        Assert.Empty(external.Warnings);
        string rendered = JsonSerializer.Serialize(external);
        foreach (string text in new[] { _root, "private", "description", "author", "metadata", "raise RuntimeError" })
            Assert.DoesNotContain(text, rendered);
        Assert.Equal(before, Snapshot(Source));
        Assert.Equal(local.Plugins, _host.InspectPlugins(token: Token).Plugins);
    }

    private static string[] Snapshot(string directory) => Directory.GetFileSystemEntries(directory, "*", SearchOption.AllDirectories)
        .Select(path => path + "|" + File.GetLastWriteTimeUtc(path).Ticks + "|" +
            (File.Exists(path) ? File.ReadAllText(path) : "")).Order().ToArray();

    [Fact]
    public void FlatAndNestedDiscoveryMatchExactRegistryKeysWithDisabledTakingPrecedence()
    {
        Manifest("flat", "name: shared\nversion: 2");
        Manifest("category/pkg", "name: shared\nversion: 3");
        Manifest("category/renamed", "name: by-name");
        Write(Source, "plugins/data/plugin.json", """
            {"$schema":"https://agent-plugins.org/schemas/1.0.0/plugin.schema.json",
             "name":"portable","version":"v1.2-beta","commands":"never-read","author":{"email":"hidden@example.test"}}
            """);
        Manifest("flat/ignored", "name: not-a-category");
        Manifest("deep/nested/third", "name: too-deep");
        Manifest(".update-copy", "name: parked");
        Manifest("__pycache__", "name: cache");
        Write(Source, "plugins/flat/plugin.yml", "name: wrong");
        Write(Source, "plugins/flat/plugin.json", """{"name":"wrong"}""");
        Write(Source, "config.yaml", """
            cli:
              plugins: {enabled: [portable]}
            plugins:
              enabled: [category/pkg, shared, by-name, PORTABLE]
              disabled: [shared]
              details:
                category/pkg: {source: hidden}
            """);
        var result = _host.InspectPlugins(Source, Token);
        Assert.Empty(result.Warnings);
        Assert.Equal(4, result.Plugins.Count);
        Assert.Contains(new PluginEntry("shared", "2", "disabled"), result.Plugins);
        Assert.Contains(new PluginEntry("shared", "3", "enabled"), result.Plugins);
        Assert.Contains(new PluginEntry("by-name", null, "enabled"), result.Plugins);
        Assert.Contains(new PluginEntry("portable", "v1.2-beta", "not enabled"), result.Plugins);
    }

    [Fact]
    public void AmbiguousFlatKeysDoNotSuggestEitherPackageWasEnabled()
    {
        Manifest("first", "name: duplicate\nversion: 1");
        Manifest("second", "name: duplicate\nversion: 2");
        Write(Source, "config.yaml", "plugins: {enabled: [duplicate]}");
        var result = _host.InspectPlugins(Source, Token);
        Assert.Equal(2, result.Plugins.Count);
        Assert.All(result.Plugins, entry => Assert.Equal("unavailable", entry.Status));
    }

    [Fact]
    public void UnsafeOrMissingNamesMalformedStructuresAndSecretsNeverSurface()
    {
        const string key = "temporary-token-private";
        _host.ConfigureTemporary(_host.Settings, key);
        string[] invalid =
        [
            "author: private", "name: *private", "name: &private hidden", "name: !!str private",
            "name: first\nname: private", "name: first\n---\nname: private", "name: hidden\nx: {<<: private}",
            "name: https://private.test", "name: private@example.test", "name: pr\u202Eivate",
            "name: sk-1234567890-private", "name: " + key, "name: folder/private",
            "name: nested\nvalue: " + new string('[', 40) + "0" + new string(']', 40),
            "name: private\n#" + new string('x', 64 * 1024)
        ];
        for (int i = 0; i < invalid.Length; i++) Manifest("hidden-" + i, invalid[i]);
        File.WriteAllBytes(Manifest("text", ""), [0xff, 0xee]);
        Write(Source, "plugins/hidden-0/plugin.json", """{"name":"nofallback"}""");
        Write(Source, "plugins/portable/plugin.json", """{"name":"valid","name":"private"}""");
        Write(Source, "plugins/untyped/plugin.json", """{"name":"untyped"}""");
        Write(Source, "plugins/number/plugin.json", """
            {"$schema":"https://agent-plugins.org/schemas/1.0.0/plugin.schema.json","name":"invalid","version":1}
            """);
        Write(Source, "plugins/invalid/plugin.json", """
            {"$schema":"https://agent-plugins.org/schemas/1.0.0/plugin.schema.json","name":"Bad_name"}
            """);
        Manifest("good", "name: valid\nversion: 1.2/hidden");
        var inventory = _host.InspectPlugins(Source, Token);
        Assert.Equal(new PluginEntry("valid", null, "not enabled"), Assert.Single(inventory.Plugins));
        Assert.NotEmpty(inventory.Warnings);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(inventory));
        Assert.DoesNotContain("hidden", JsonSerializer.Serialize(inventory));
    }

    [Theory]
    [InlineData("plugins: {enabled: [good], disabled: ['private', {x: 2}]}")]
    [InlineData("plugins: {enabled: good}")]
    [InlineData("plugins: {enabled: [good], enabled: [private]}")]
    [InlineData("plugins: {enabled: [good]}\n---\ninvalid: private")]
    [InlineData("plugins: {enabled: [good]}\nsecret: &private hello")]
    [InlineData("plugins: {enabled: [good]}\nprivate: [")]
    [InlineData(null)]
    public void UntrustedConfigNeverLeavesPartialStatusOrLeaksDiagnostics(string? config)
    {
        Manifest("folder", "name: good");
        Write(Source, "config.yaml", config ?? "plugins: {enabled: [good]}\n#" + new string('x', 1024 * 1024));
        var inventory = _host.InspectPlugins(Source, Token);
        Assert.Equal("unavailable", Assert.Single(inventory.Plugins).Status);
        Assert.Single(inventory.Warnings);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(inventory));
    }

    [Fact]
    public void RefusesLinksAndSpecialFilesWithoutLoadingAlternateManifest()
    {
        if (OperatingSystem.IsWindows()) return;
        string outside = Write(_root, "external/plugin.yaml", "name: outside-private");
        string config = Write(_root, "config.yaml", "plugins: {enabled: [valid]}");
        Manifest("one", "name: valid");
        Write(Source, "plugins/two/plugin.yml", "name: nofallback");
        File.CreateSymbolicLink(Path.Combine(Source, "plugins", "two", "plugin.yaml"), outside);
        Directory.CreateSymbolicLink(Path.Combine(Source, "plugins", "three"), Path.GetDirectoryName(outside)!);
        File.CreateSymbolicLink(Path.Combine(Source, "config.yaml"), config);
        Directory.CreateDirectory(Path.Combine(Source, "plugins", "four"));
        Directory.CreateDirectory(Path.Combine(Source, "plugins", "five"));
        Assert.Equal(0, MakeFifo(Path.Combine(Source, "plugins", "four", "plugin.yaml"), 0x180));
        Assert.Equal(0, Link(outside, Path.Combine(Source, "plugins", "five", "plugin.yaml")));
        var inventory = _host.InspectPlugins(Source, Token);
        Assert.Equal(new PluginEntry("valid", null, "unavailable"), Assert.Single(inventory.Plugins));
        Assert.DoesNotContain("private", JsonSerializer.Serialize(inventory));
        string alias = Path.Combine(_root, "linked");
        Directory.CreateSymbolicLink(alias, Source);
        Refused(alias);
        string parent = Path.Combine(_root, "parent");
        Directory.CreateSymbolicLink(parent, _root);
        Refused(Path.Combine(parent, "private-source"));
        Directory.CreateSymbolicLink(Path.Combine(_profile.Home, "plugins"), Path.Combine(Source, "plugins"));
        Refused(null);
    }

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakeFifo(string path, int mode);

    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link(string source, string destination);

    [Fact]
    public void BoundsDirectoryEntriesManifestCountAndCancellation()
    {
        for (int i = 0; i < 128; i++) Manifest("folder-" + i, "name: n-" + i);
        Assert.Equal(128, _host.InspectPlugins(Source, Token).Plugins.Count);
        Manifest("one-more", "name: extra");
        Refused(Source);
        for (int i = 0; i < 1025; i++)
            Write(_profile.Home, "plugins/sub/entry-" + i, "");
        Refused(null);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => _host.InspectPlugins(Source, stop.Token));
    }

    [Fact]
    public void RejectsUnselectedSourcesAndDoesNotCreateMissingDirectories()
    {
        Assert.Empty(_host.InspectPlugins(token: Token).Plugins);
        Assert.False(Directory.Exists(Path.Combine(_profile.Home, "plugins")));
        Refused("");
        Refused(Source);
        Refused("//private/share");
        Refused(@"\\private\share");
        Assert.False(Directory.Exists(Source));
    }

    private void Refused(string? source)
    {
        var error = Assert.Throws<InvalidOperationException>(() => _host.InspectPlugins(source, Token));
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(_root, error.ToString());
    }

    public void Dispose()
    {
        _host.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
