using Hermes.Application;
using Hermes.Runtime;

namespace Hermes.Desktop.Tests;

public sealed class ModelVisibilityStorageTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesVisibility-");
    private const string Credential = "private-visibility-fixture-key";
    private readonly Preferences _route = new()
    {
        Model = "Base-model",
        BaseUrl = "https://example.invalid/tenant-a/v1",
        KeyVariable = "HERMES_MODEL_VISIBILITY_TEST_KEY",
        Protocol = ProviderKind.ChatCompletions
    };

    private AgentHost Open(string profile = "default")
    {
        var host = new AgentHost(new Profile(_root.FullName, profile), _ => throw new InvalidOperationException("No generation expected."));
        host.Configure(_route, Credential);
        return host;
    }

    private static AgentHost.FavoriteModels.ModelVisibility Read(AgentHost host) =>
        Assert.IsType<AgentHost.FavoriteModels>(host.OpenFavoriteModels()).Visibility();

    private static string[] Paths(AgentHost host) => Directory.GetFiles(host.Profile.Home, "model-visibility-*.json");
    private static string[] Catalog(int size) => Enumerable.Range(1, size).Select(i => $"Vendor/opaque-{i:D5}").ToArray();

    [Fact]
    public void ReadOnlyBrowsingKeepsFirstFiftyAndNeverStoresTheCatalog()
    {
        using var host = Open();
        var catalog = Catalog(16_384);
        var list = Read(host);
        list.Populate(["local", catalog[0]], catalog);
        Assert.Equal(16_385, list.Models.Count);
        Assert.Equal(["local", .. catalog.Take(50)], list.Models.Where(id => !list.IsHidden(id)).ToArray());
        Assert.Empty(Paths(host));
        Assert.Throws<InvalidDataException>(() => list.Populate([], [.. catalog, "too-many"]));
        Assert.Equal(16_385, list.Models.Count);
        list.Set(catalog[^1], true);
        var file = Assert.Single(Paths(host));
        string json = File.ReadAllText(file);
        Assert.DoesNotContain("opaque-", json);
        Assert.DoesNotContain(_route.BaseUrl, json);
        Assert.DoesNotContain(Credential, json);
        Assert.DoesNotContain("local", json);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        var reloaded = Read(host);
        reloaded.Populate([], catalog);
        Assert.False(reloaded.IsHidden(catalog[^1]));
        Assert.True(reloaded.IsHidden(catalog[^2]));
    }

    [Fact]
    public void DecisionsSurviveReorderOmissionAndNewArrivalsWithoutFoldingVariants()
    {
        using var host = Open();
        var catalog = Catalog(100);
        var list = Read(host);
        list.Populate([], [.. catalog, "gpt-6", "gpt-6-fast", "gpt-6-900k", "GPT-6"]);
        list.Set(catalog[0], false);
        list.Set(catalog[^1], true);
        list.Set("gpt-6-fast", true);
        Assert.True(list.IsHidden("gpt-6"));
        Assert.True(list.IsHidden("GPT-6"));
        Assert.True(list.IsHidden("gpt-6-900k"));
        list.Populate([], ["transient", catalog[1]]);
        list.Set("transient", false);
        list = Read(host);
        list.Populate([], ["brand-new", .. catalog.Reverse()]);
        Assert.False(list.IsHidden("brand-new"));
        Assert.True(list.IsHidden(catalog[0]));
        Assert.False(list.IsHidden(catalog[1]));
        Assert.False(list.IsHidden(catalog[^1]));
        Assert.True(list.IsHidden(catalog[^2]));
    }

    [Fact]
    public void ExplicitlyHidingEveryModelSuppressesNewArrivalsUntilShowingAgain()
    {
        using var host = Open();
        var list = Read(host);
        list.Populate([], ["a", "b"]);
        list.Set("a", false);
        list.Set("b", false);
        list = Read(host);
        list.Populate([], ["a", "b", "c"]);
        Assert.All(list.Models, id => Assert.True(list.IsHidden(id)));
        list.Set("b", true);
        list.Populate([], ["a", "b", "c", "d"]);
        Assert.Equal(["b", "d"], list.Models.Where(id => !list.IsHidden(id)));
        list.SetAll(false);
        list.Populate([], ["a", "b", "new"]);
        Assert.All(list.Models, id => Assert.True(list.IsHidden(id)));
        list.SetAll(true);
        Assert.All(list.Models, id => Assert.False(list.IsHidden(id)));
    }

    [Fact]
    public void ManualIdsSurviveResetAndCanBeForgottenWithoutRemovingTheirStars()
    {
        using var host = Open();
        var source = host.OpenFavoriteModels()!;
        var list = source.Visibility();
        list.Populate([], Catalog(100));
        list.Add("manual/vendor:latest");
        source.Set("manual/vendor:latest", true);
        list.SetAll(false);
        list.Reset();
        list = Read(host);
        list.Populate([], Catalog(100));
        Assert.Equal(51, list.Models.Count(id => !list.IsHidden(id)));
        Assert.True(list.IsManual("manual/vendor:latest"));
        list.Remove("manual/vendor:latest");
        Assert.Empty(Read(host).Models);
        Assert.DoesNotContain("vendor:latest", File.ReadAllText(Assert.Single(Paths(host))));
        Assert.Equal(["manual/vendor:latest"], source.Read());
        Assert.Equal(_route.Model, host.Settings.Model);
        Assert.Empty(host.Store.List());
    }

    [Theory]
    [InlineData("origin")]
    [InlineData("path")]
    [InlineData("protocol")]
    [InlineData("variable")]
    public void SelectionsBelongOnlyToTheSavedRouteAndProfile(string change)
    {
        using var host = Open();
        using var other = Open("work");
        var list = Read(host);
        list.Add("profile-specific");
        Assert.Empty(Read(other).Models);
        host.Configure(change switch
        {
            "origin" => _route with { BaseUrl = "https://other.invalid/tenant-a/v1" },
            "path" => _route with { BaseUrl = "https://example.invalid/tenant-b/v1" },
            "protocol" => _route with { Protocol = ProviderKind.Responses },
            _ => _route with { KeyVariable = "ANOTHER_FIXTURE_KEY" }
        }, Credential);
        Assert.Throws<InvalidOperationException>(list.Reset);
        Assert.Empty(Read(host).Models);
        Read(host).Add("different-route");
        host.Configure(_route with { Model = "new-default" }, "replacement-key");
        Assert.Equal(["profile-specific"], Read(host).Models);
    }

    [Fact]
    public void ChangesFromAnotherDialogOrReplacementWithIdenticalBytesInvalidateOldEdits()
    {
        using var host = Open();
        using var other = Open();
        var first = Read(host);
        var second = Read(other);
        first.Add("existing");
        Assert.Throws<InvalidOperationException>(() => second.Add("stale"));
        var latest = Read(other);
        first.SetAll(false);
        Assert.Throws<InvalidOperationException>(latest.Reset);
        string file = Assert.Single(Paths(host));
        File.Copy(file, file + ".new");
        File.Move(file + ".new", file, true);
        Assert.Throws<InvalidOperationException>(() => first.Remove("existing"));
        Assert.Equal(["existing"], Read(host).Models);
        Assert.True(Read(host).IsHidden("existing"));
    }

    [Fact]
    public void InvalidOrSensitiveIdsAndChangedCredentialsCannotBeWritten()
    {
        using var host = Open();
        var list = Read(host);
        foreach (var id in new[] { "prefix-" + Credential, "abc\nsecret", "hermes-live:private", "invalid value", "" })
        {
            var error = Assert.Throws<ArgumentException>(() => list.Add(id));
            if (id.Length > 0) Assert.DoesNotContain(id, error.Message);
        }
        Assert.Empty(Paths(host));
        list.Add("future-credential");
        var path = Assert.Single(Paths(host));
        var settings = File.ReadAllText(path);
        host.Configure(_route, "future-credential");
        Assert.Throws<InvalidDataException>(() => Read(host));
        Assert.Throws<ArgumentException>(() => list.Add("other-value"));
        Assert.Equal(settings, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"version":1,"scope":"$scope","hideAll":false,"shown":[],"hidden":[],"manual":[null]}""")]
    [InlineData("""{"version":1,"scope":"$scope","hideAll":false,"shown":["bad"],"hidden":[],"manual":[]}""")]
    public void CorruptDataIsNeverReplaced(string broken)
    {
        using var host = Open();
        Read(host).Add("test");
        var path = Assert.Single(Paths(host));
        broken = broken.Replace("$scope", Path.GetFileNameWithoutExtension(path)["model-visibility-".Length..]);
        File.WriteAllText(path, broken);
        Assert.Throws<InvalidDataException>(() => Read(host));
        Assert.Equal(broken, File.ReadAllText(path));
    }

    [Fact]
    public void ShowingAllOfflineRestoresPreviouslyLoadedIdsWithoutAnotherRequest()
    {
        using var host = Open();
        var list = Read(host);
        var ids = Catalog(500);
        list.Populate([], ids);
        list.SetAll(false);
        var restarted = Read(host);
        restarted.Populate(["current"], []);
        Assert.True(restarted.IsHidden("current"));
        restarted.SetAll(true);
        var refreshed = Read(host);
        refreshed.Populate(["current"], ids);
        Assert.All(ids, id => Assert.False(refreshed.IsHidden(id)));
    }

    [Fact]
    public void ForeignFileCopiedOverAnotherScopeCannotTransferReadableIds()
    {
        using var host = Open();
        using var other = Open("second");
        Read(host).Add("first-profile");
        Read(other).Add("second-profile");
        var target = Assert.Single(Paths(other));
        File.Copy(Assert.Single(Paths(host)), target, overwrite: true);
        var ex = Assert.Throws<InvalidDataException>(() => Read(other));
        Assert.DoesNotContain("first-profile", ex.Message);
        Assert.Contains("first-profile", File.ReadAllText(target));
    }

    [Fact]
    public void LinkedPreferencesDoNotProvideOrReplaceIds()
    {
        if (OperatingSystem.IsWindows()) return;
        using var host = Open();
        var list = Read(host);
        list.Add("existing");
        var path = Assert.Single(Paths(host));
        var target = Path.Combine(_root.FullName, "outside.json");
        File.Move(path, target);
        var original = File.ReadAllBytes(target);
        File.CreateSymbolicLink(path, target);
        Assert.Throws<UnauthorizedAccessException>(() => Read(host));
        Assert.Throws<UnauthorizedAccessException>(() => list.SetAll(false));
        Assert.Equal(original, File.ReadAllBytes(target));
    }

    public void Dispose() => _root.Delete(true);
}
