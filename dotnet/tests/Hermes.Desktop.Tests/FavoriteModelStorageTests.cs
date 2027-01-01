using System.Text.Json;
using Hermes.Application;
using Hermes.Runtime;

namespace Hermes.Desktop.Tests;

public sealed class FavoriteModelsStorageTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesFavorites-");
    private const string Credential = "private-fixture-key";
    private readonly Preferences _route = new()
    {
        Model = "Base-model",
        BaseUrl = "https://example.invalid/tenant-a/v1",
        KeyVariable = "HERMES_MODEL_FAVORITES_TEST_KEY",
        Protocol = ProviderKind.ChatCompletions
    };

    private AgentHost Open(string profile = "default")
    {
        var host = new AgentHost(new Profile(_root.FullName, profile), _ => throw new InvalidOperationException("No generation expected."));
        host.Configure(_route, Credential);
        return host;
    }

    private static AgentHost.FavoriteModels Favorites(AgentHost host) =>
        Assert.IsType<AgentHost.FavoriteModels>(host.OpenFavoriteModels());

    private static string PathFor(AgentHost host) => Path.Combine(host.Profile.Home, "favorite-models.json");

    [Fact]
    public void FavoriteModelsAreOfflineOrderedDeduplicatedAndPrivateToTheProfile()
    {
        using (var host = Open())
        {
            var list = Favorites(host);
            var prior = File.ReadAllBytes(host.Profile.SettingsPath);
            Assert.Empty(list.Read());
            Assert.False(File.Exists(PathFor(host)));
            Assert.Equal(["Vendor/A:latest"], list.Set("Vendor/A:latest", true));
            Assert.Equal(["Vendor/A:latest", "vendor/a:latest"], list.Set("vendor/a:latest", true));
            Assert.Equal(["Vendor/A:latest", "vendor/a:latest"], list.Set("Vendor/A:latest", true));
            Assert.Equal(["vendor/a:latest"], list.Set("Vendor/A:latest", false));
            Assert.Equal(["vendor/a:latest", "Vendor/A:latest"], list.Set("Vendor/A:latest", true));
            Assert.Equal(prior, File.ReadAllBytes(host.Profile.SettingsPath));
            Assert.Equal("Base-model", host.Settings.Model);
            Assert.Empty(host.Store.List());
            string saved = File.ReadAllText(PathFor(host));
            Assert.DoesNotContain(_route.KeyVariable, saved);
            Assert.DoesNotContain("example.invalid", saved);
            Assert.DoesNotContain("tenant-a", saved);
            Assert.DoesNotContain(Credential, saved);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(PathFor(host)));
        }
        using var reopened = Open();
        using var other = Open("another");
        Assert.Empty(Favorites(other).Read());
        File.Copy(PathFor(reopened), PathFor(other));
        Assert.Empty(Favorites(other).Read());
        var command = ModelOptionsCommand.Parse("/model", "pick").Select("vendor/a:latest");
        Assert.Throws<InvalidOperationException>(() => Favorites(reopened).Review(other, null, null, null, command));
        Assert.Equal(["vendor/a:latest", "Vendor/A:latest"], Favorites(reopened).Read());
    }

    [Theory]
    [InlineData("origin")]
    [InlineData("path")]
    [InlineData("protocol")]
    [InlineData("variable")]
    public void FavoriteModelsRecheckTheExactRouteBeforeViewingChangingOrSelecting(string part)
    {
        using var host = Open();
        var original = Favorites(host);
        original.Set("private-model", true);
        host.Configure(part switch
        {
            "origin" => _route with { BaseUrl = "https://other.invalid/tenant-a/v1" },
            "path" => _route with { BaseUrl = "https://example.invalid/tenant-b/v1" },
            "protocol" => _route with { Protocol = ProviderKind.Responses },
            _ => _route with { KeyVariable = "ANOTHER_FIXTURE_KEY" }
        }, Credential);
        Assert.Throws<InvalidOperationException>(original.Read);
        Assert.Throws<InvalidOperationException>(() => original.Set("stale-model", true));
        Assert.Throws<InvalidOperationException>(() => original.CheckSelection("private-model"));
        var changed = Favorites(host);
        Assert.Empty(changed.Read());
        changed.Set("another-model", true);
        host.Configure(_route with { Model = "another-default" }, "rotated-key");
        Assert.Equal(["private-model"], Favorites(host).Read());
    }

    [Fact]
    public void FavoriteModelsMergeExplicitIntentAcrossWindowsAndRejectAChangedProfile()
    {
        using var first = Open();
        using var second = Open();
        var a = Favorites(first);
        var b = Favorites(second);
        Assert.Empty(a.Read());
        Assert.Empty(b.Read());
        a.Set("first", true);
        Assert.Equal(["first", "second"], b.Set("second", true));
        a.Set("first", false);
        Assert.Equal(["second"], b.Set("first", false));
        second.Configure(_route with { KeyVariable = "OTHER_VARIABLE" }, Credential);
        Assert.Throws<InvalidOperationException>(() => a.Set("late", true));
        Assert.Null(first.OpenFavoriteModels());
        Assert.Empty(Favorites(second).Read());
    }

    [Fact]
    public void FavoriteModelsRejectProvisionalDisabledOrServerProviders()
    {
        using var host = Open();
        var original = Favorites(host);
        host.ConfigureTemporary(_route with { BaseUrl = "https://provisional.invalid/" }, Credential);
        Assert.Null(host.OpenFavoriteModels());
        Assert.Throws<InvalidOperationException>(() => original.Set("other", true));
        host.Configure(_route, "");
        Assert.Null(host.OpenFavoriteModels());
        host.Configure(_route, "invalid header");
        Assert.Null(host.OpenFavoriteModels());
        host.Configure(_route with { Model = "" }, Credential);
        Assert.Null(host.OpenFavoriteModels());
        host.Configure(_route, Credential);
        using var pin = host.PinApiSettings(host.Settings, ["other-key"]);
        Assert.Null(host.OpenFavoriteModels());
        Assert.False(File.Exists(PathFor(host)));
    }

    [Theory]
    [InlineData(Credential)]
    [InlineData("example/private-fixture-key")]
    [InlineData("sk-demo-test-credential-never-store")]
    [InlineData("hermes-live:placeholder")]
    [InlineData("https://example.invalid/private")]
    [InlineData("../secret")]
    [InlineData("name?token=something")]
    [InlineData("name\u202eother")]
    [InlineData("name\nsecond")]
    [InlineData("--global")]
    [InlineData("")]
    public void FavoriteModelsOmitSensitiveAndUnsafeCandidatesWithoutEchoingTheirValue(string unsafeId)
    {
        using var host = Open();
        var list = Favorites(host);
        Assert.Equal(["listed"], list.Candidates([unsafeId, "listed", "listed"]));
        var error = Assert.Throws<ArgumentException>(() => list.Set(unsafeId, true));
        if (unsafeId.Length > 0) Assert.DoesNotContain(unsafeId, error.Message);
        Assert.Throws<ArgumentException>(() => list.CheckSelection(unsafeId));
        Assert.False(File.Exists(PathFor(host)));
    }

    [Fact]
    public void FavoriteModelsRevalidateSecretsAndLeaveDamagedFilesUntouched()
    {
        using var host = Open();
        var list = Favorites(host);
        list.Set("later-key", true);
        var original = File.ReadAllBytes(PathFor(host));
        host.Configure(_route, "later-key");
        Assert.Throws<InvalidDataException>(list.Read);
        Assert.Throws<InvalidDataException>(() => list.Set("new", true));
        Assert.Equal(original, File.ReadAllBytes(PathFor(host)));
        foreach (var text in new[] { "null", "[null]", "[{}]", "[{\"route\":null}]", "[{\"extra\":\"broken\"}]" })
        {
            File.WriteAllText(PathFor(host), text);
            Assert.Throws<InvalidDataException>(list.Read);
            Assert.Throws<InvalidDataException>(() => list.Set("example", true));
            Assert.Equal(text, File.ReadAllText(PathFor(host)));
        }
        File.WriteAllText(PathFor(host), new string('x', 170 * 1024));
        Assert.ThrowsAny<IOException>(list.Read);
    }

    [Fact]
    public void FavoriteModelsRefuseAdditionalEntriesUntilThereIsRoom()
    {
        using var host = Open();
        var list = Favorites(host);
        list.Set("initial", true);
        using var original = JsonDocument.Parse(File.ReadAllBytes(PathFor(host)));
        string route = original.RootElement[0].GetProperty("route").GetString()!;
        File.WriteAllBytes(PathFor(host), JsonSerializer.SerializeToUtf8Bytes(
            Enumerable.Range(1, 256).Select(number => new { route, model = "model-" + number })));
        Assert.Throws<InvalidOperationException>(() => list.Set("another", true));
        list.Set("model-1", false);
        Assert.Equal("another", list.Set("another", true)[^1]);
    }

    [Fact]
    public void FavoriteModelsDoNotFollowLinkedPreferences()
    {
        if (OperatingSystem.IsWindows()) return;
        using var host = Open();
        var list = Favorites(host);
        string elsewhere = Path.Combine(_root.FullName, "other.json");
        File.WriteAllText(elsewhere, "[]");
        File.CreateSymbolicLink(PathFor(host), elsewhere);
        Assert.Throws<UnauthorizedAccessException>(list.Read);
        Assert.Throws<UnauthorizedAccessException>(() => list.Set("other", true));
        Assert.Equal("[]", File.ReadAllText(elsewhere));
    }

    public void Dispose() => _root.Delete(true);
}
