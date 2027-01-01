using Hermes.Runtime;

namespace Hermes.Application.Tests;

public sealed class MixtureSettingsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesMixture-");
    private readonly Profile _profile;
    private readonly MixtureSettings _settings;
    private static readonly FallbackEndpoint First = new(ProviderKind.ChatCompletions, "https://one.invalid/v1", "fixture-a");
    private static readonly FallbackEndpoint Second = new(ProviderKind.Anthropic, "https://two.invalid", "fixture-b");
    private static readonly FallbackEndpoint Third = new(ProviderKind.Responses, "http://127.0.0.1:7080/v1", "fixture-c");
    private static readonly MixturePreset Example = new(First, Second, First, Third);
    private string FileName => Path.Combine(_profile.Home, "moa.json");

    public MixtureSettingsTests()
    {
        _profile = new Profile(_root.FullName);
        _settings = new MixtureSettings(_profile, () => []);
    }

    public void Dispose() => _root.Delete(true);

    private MixturePreset Save()
    {
        _settings.Apply(_settings.Review(Example));
        return Assert.IsType<MixturePreset>(_settings.Read());
    }

    [Fact]
    public void DestinationDisplayWithholdsSecretFragmentsMalformedOriginsAndControls()
    {
        const string label = "previous-route";
        string id = new('c', 64);
        var display = new MixtureSettings(_profile, () => [label, id]).Labels(null);
        string text = display.DescribeRoute(label, "https://previous-route.invalid", id);
        Assert.DoesNotContain(label, text);
        Assert.DoesNotContain(id[..12], text);
        Assert.Equal("Title ***", display.Visible("Title " + label));
        Assert.DoesNotContain("user", display.DescribeRoute("editor", "https://user@example.com", ""));
        Assert.DoesNotContain("/api", display.DescribeRoute("editor", "https://one.invalid/api", ""));
        Assert.DoesNotContain("hidden", display.DescribeRoute("hidden\u202e", "https://one.invalid", ""));
        Assert.Contains("https://one.invalid [dddddddddddd]", display.DescribeRoute("editor", "https://one.invalid", new('d', 64)));
    }

    [Fact]
    public void ReadAndReviewRemainLocalReadOnlyAndApprovalIncludesBothVersions()
    {
        Assert.Null(_settings.Read());
        Assert.Throws<InvalidOperationException>(() => _settings.Review(null));
        var review = _settings.Review(Example);
        Assert.Empty(Directory.GetFileSystemEntries(_profile.Home));
        Assert.Contains("default", review.Approval.Details);
        Assert.Contains("Advisor 3", review.Approval.Details);
        Assert.Contains("Aggregator", review.Approval.Details);
        Assert.Equal("save_moa", review.Approval.ToolName);
        foreach (var route in Example.Routes())
        {
            Assert.Contains(route.BaseUrl, review.Approval.Details);
            Assert.Contains(route.Model, review.Approval.Details);
        }
        _settings.Apply(review);
        Assert.Equal(Example, _settings.Read());
        Assert.Throws<InvalidOperationException>(() => _settings.Apply(review));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FileName));
        var changed = Example with { Third = null, Aggregator = First with { Model = "other-aggregator" } };
        var next = _settings.Review(changed);
        Assert.Contains("fixture-c", next.Approval.Details);
        Assert.Contains("other-aggregator", next.Approval.Details);
        _settings.Apply(next);
        Assert.Equal(changed, _settings.Read());
        var clear = _settings.Review(null);
        Assert.Equal("clear_moa", clear.Approval.ToolName);
        Assert.Contains("other-aggregator", clear.Approval.Details);
        _settings.Apply(clear);
        Assert.Null(_settings.Read());
        Assert.False(File.Exists(FileName));
        Assert.False(File.Exists(_profile.SettingsPath));
    }

    [Fact]
    public void OnlyTheExactPresetReadFromThisLiveHostIsBoundForDispatch()
    {
        var current = Save();
        _settings.EnsureCurrent(current);
        _settings.ValidateQuestion(current, "Should this be staged?");
        Assert.Throws<ArgumentException>(() => _settings.ValidateQuestion(current, "Inspect @file:report.md"));
        Assert.Throws<InvalidOperationException>(() => _settings.EnsureCurrent(Example));
        Assert.Throws<InvalidOperationException>(() => _settings.EnsureCurrent(current with { }));
        var other = new MixtureSettings(_profile, () => []);
        Assert.Throws<InvalidOperationException>(() => other.EnsureCurrent(current));
        Assert.Throws<InvalidOperationException>(() => other.ValidateQuestion(current, "Other client"));
        var different = new MixtureSettings(new Profile(_root.FullName, "second"), () => []);
        Assert.Null(different.Read());
        Assert.Throws<InvalidOperationException>(() => different.Apply(_settings.Review(null)));
        Assert.True(File.Exists(FileName));
        var competing = other.Review(null);
        _settings.Apply(_settings.Review(Example with { Third = null }));
        Assert.Throws<InvalidOperationException>(() => _settings.EnsureCurrent(current));
        Assert.Throws<InvalidOperationException>(() => _settings.ValidateQuestion(current, "Expired draft"));
        Assert.Throws<InvalidOperationException>(() => other.Apply(competing));
        Assert.Null(_settings.Read()!.Third);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReplacingSourceOrChangingBytesEvenWithSameWriteTimeInvalidatesTheReview(bool replace)
    {
        var current = Save();
        var clear = _settings.Review(null);
        string raw = File.ReadAllText(FileName);
        var modified = File.GetLastWriteTimeUtc(FileName);
        if (replace) Profile.WriteAtomic(FileName, raw);
        else File.WriteAllText(FileName, raw.Replace("fixture-a", "fixture-d"));
        File.SetLastWriteTimeUtc(FileName, modified);
        Assert.Throws<InvalidOperationException>(() => _settings.EnsureCurrent(current));
        Assert.Throws<InvalidOperationException>(() => _settings.Apply(clear));
        Assert.True(File.Exists(FileName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReplacingTheWholeProfileInvalidatesBothCreationAndRemoval(bool existing)
    {
        if (existing) Save();
        var review = _settings.Review(existing ? null : Example);
        string moved = _profile.Home + "-old";
        Directory.Move(_profile.Home, moved);
        Directory.CreateDirectory(_profile.Home);
        if (existing) File.Move(Path.Combine(moved, "moa.json"), FileName);
        Assert.Throws<InvalidOperationException>(() => _settings.Read());
        Assert.Throws<InvalidOperationException>(() => _settings.Apply(review));
        Assert.Equal(existing, File.Exists(FileName));
    }

    [Fact]
    public void ConcurrentCreationCannotOverwriteAnotherDecision()
    {
        var mine = _settings.Review(Example);
        var other = new MixtureSettings(_profile, () => []);
        var competing = Example with { Third = null };
        other.Apply(other.Review(competing));
        Assert.Throws<InvalidOperationException>(() => _settings.Apply(mine));
        Assert.Equal(competing, _settings.Read());
    }

    [Theory]
    [InlineData("http://insecure.invalid/v1")]
    [InlineData("https://one.invalid/v1?secret=hidden")]
    [InlineData("https://one.invalid/v1?")]
    [InlineData("https://one.invalid/v1#fragment")]
    [InlineData("https://one.invalid/v1%3Fsecret%3Dhidden")]
    [InlineData("https://@one.invalid")]
    [InlineData("https://name:hidden@one.invalid")]
    [InlineData("https://one.invalid/../v1")]
    [InlineData("https://one.invalid\\@two.invalid")]
    [InlineData("https://one.invalid/v1\u202e")]
    [InlineData("https://one.invalid/sk-example-private-value")]
    [InlineData("file:///example")]
    [InlineData("")]
    public void RejectsUnsafeAddressesWithoutEchoingTheInput(string url)
    {
        var preset = Example with { First = First with { BaseUrl = url } };
        var error = Assert.Throws<ArgumentException>(() => _settings.Review(preset));
        Assert.DoesNotContain("hidden", error.Message.Replace("hidden characters", ""));
        Assert.DoesNotContain("sk-example", error.Message);
        Assert.False(File.Exists(FileName));
    }

    [Fact]
    public void AdvisorsMustBeDistinctAndVariablesCannotSpanDestinations()
    {
        MixtureSettings.Validate(Example);
        MixtureSettings.Validate(new(First, Second, Second));
        MixtureSettings.Validate(Example with { Aggregator = First with { Model = "merge" } });
        foreach (var invalid in new MixturePreset[]
        {
            new(First, First, Third), new(First, Second, Second, First),
            new(null!, Second, Third), new(First, Second, null!),
            new(First with { Protocol = (ProviderKind)211 }, Second, First),
            new(First with { KeyVariable = "MY_KEY" }, Second with { KeyVariable = "my_key" }, Third),
            new(First with { Model = " " }, Second, First),
            new(First with { Model = "bad\u0000text" }, Second, First),
            new(First with { Model = "sk-private-example-value" }, Second, First),
            new(First with { KeyVariable = "TOKEN=some-value" }, Second, First),
            new(First with { KeyVariable = "sk_example_secret_value" }, Second, First),
        }) Assert.Throws<ArgumentException>(() => MixtureSettings.Validate(invalid));
        Assert.False(File.Exists(FileName));
    }

    [Fact]
    public void ConfiguredSecretsNeverEnterTheReviewOrFileAndMissingKeysDoNotBlockClearing()
    {
        string variable = "HERMES_TEST_MIX_" + Guid.NewGuid().ToString("N");
        string key = "temporary-fixture-credential";
        var first = First with { KeyVariable = variable };
        var preset = new MixturePreset(first, Second, first);
        using var host = new AgentHost(_profile, _ => throw new InvalidOperationException("No provider expected."));
        host.ConfigureTemporary(new Preferences { Model = "primary" }, "synthetic-primary-credential");
        try
        {
            Environment.SetEnvironmentVariable(variable, key);
            Assert.Throws<ArgumentException>(() =>
                host.Mixtures.Review(preset with { Second = Second with { Model = key } }));
            Assert.Throws<ArgumentException>(() => host.Mixtures.Review(preset with
                { Second = Second with { BaseUrl = "https://two.invalid/synthetic-primary-credential" } }));
            var review = host.Mixtures.Review(preset);
            Assert.Contains(variable, review.Approval.Details);
            Assert.DoesNotContain(key, review.Approval.Details);
            host.Mixtures.Apply(review);
            Assert.Throws<ArgumentException>(() => host.Mixtures.ValidateQuestion(host.Mixtures.Read()!, $"Show {key}"));
            Assert.DoesNotContain(key, File.ReadAllText(FileName));
            Assert.Contains(variable, File.ReadAllText(FileName));
            Assert.Throws<ArgumentException>(() => host.Mixtures.Review(Example with
                { First = First with { Model = key } }));
            var stale = host.Mixtures.Review(Example with { First = First with { Model = "reassigned-key-value" } });
            Environment.SetEnvironmentVariable(variable, "reassigned-key-value");
            Assert.Throws<ArgumentException>(() => host.Mixtures.Apply(stale));
            Assert.DoesNotContain("reassigned-key-value", File.ReadAllText(FileName));
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
        Assert.Equal(preset, host.Mixtures.Read());
        host.Mixtures.Apply(host.Mixtures.Review(null));
        Assert.Null(host.Mixtures.Read());
        Assert.Equal("primary", host.Settings.Model);
    }

    [Fact]
    public void InvalidOrOversizedSettingsNeverBecomeUsableOrAppearInDiagnostics()
    {
        Save();
        string valid = File.ReadAllText(FileName);
        foreach (string value in new[]
        {
            valid.Replace("fixture-a", "sk-private-example-value"),
            valid.Replace("https://one.invalid/v1", "https://one.invalid/v1?credential=fixture-only"),
            valid.Replace("\"version\": 1", "\"version\": 1, \"version\": 1"),
            valid.Replace("\"version\": 1", "\"version\": 9"),
            valid.Replace("\"version\": 1", "\"version\": 1, \"key\": \"fixture-only\""),
            valid.Replace("\"ChatCompletions\"", "0"),
            "{\"preset\":\"fixture-only\"}",
            "{}"
        })
        {
            File.WriteAllText(FileName, value);
            var error = Assert.Throws<InvalidDataException>(() => _settings.Read());
            Assert.DoesNotContain("fixture-only", error.Message);
            Assert.DoesNotContain("sk-private", error.Message);
            Assert.Throws<InvalidDataException>(() => _settings.Review(Example));
        }
        File.WriteAllText(FileName, new string('x', 32 * 1024 + 1));
        Assert.Throws<IOException>(() => _settings.Read());
    }

    [Fact]
    public void SymlinksAndReplacedLeaseFilesDoNotPermitPublication()
    {
        if (OperatingSystem.IsWindows()) return;
        string original = Path.Combine(_root.FullName, "external.json");
        var review = _settings.Review(Example);
        File.WriteAllText(original, "untouched");
        File.CreateSymbolicLink(FileName, original);
        Assert.Throws<UnauthorizedAccessException>(() => _settings.Read());
        Assert.Throws<UnauthorizedAccessException>(() => _settings.Apply(review));
        File.Delete(FileName);
        review = _settings.Review(Example);
        File.CreateSymbolicLink(Path.Combine(_profile.Home, "moa.lock"), original);
        Assert.Throws<UnauthorizedAccessException>(() => _settings.Apply(review));
        Assert.False(File.Exists(FileName));
        Assert.Equal("untouched", File.ReadAllText(original));
    }
}
