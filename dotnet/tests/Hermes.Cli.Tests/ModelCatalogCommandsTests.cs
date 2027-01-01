using Hermes.LocalModels.Tests;

namespace Hermes.Cli.Tests;

public sealed class ModelCatalogCommandsTests
{
    [Fact]
    public async Task CatalogIsReadOnlyAndNeedsNoConfiguredProfile()
    {
        using var fixture = new CliFixture();
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var root = Path.Join(fixture.Root, "unused");
        var code = await fixture.App(TextReader.Null, output, diagnostics)
            .RunAsync(["--home", root, "local", "catalog", "--json"], fixture.Token);
        var result = new CliResult(code, output.ToString(), diagnostics.ToString());
        Assert.Equal(0, result.Code);
        Assert.Empty(result.Error);
        var items = result.Json.GetProperty("models").EnumerateArray().ToArray();
        Assert.Equal(7, items.Length);
        Assert.Equal(3, items.Count(item => item.GetProperty("requiresAssembly").GetBoolean()));
        foreach (var item in items)
        {
            bool split = item.GetProperty("fileCount").GetInt32() > 1;
            Assert.Equal(split, item.GetProperty("requiresAssembly").GetBoolean());
            Assert.Equal(!split, item.GetProperty("standalone").GetBoolean());
            Assert.NotEqual("unsupported-split", item.GetProperty("fitReason").GetString());
        }
        Assert.InRange(items.Count(item => item.GetProperty("recommended").GetBoolean()), 0, 1);
        Assert.False(Directory.Exists(root));
        var text = await fixture.Ok("local", "catalog");
        Assert.Contains("CPU text only", text.Out);
        Assert.Equal(3, text.Out.Split("parts, assemble first").Length - 1);
        Assert.DoesNotContain("Unsupported split build", text.Out);
        Assert.Contains("local merge FIRST_PART", text.Out);
        Assert.Contains("No model is downloaded", text.Out);
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task StagingRequiresAnIndividualDecisionAndListsOnlyProfileCopies()
    {
        using var fixture = new CliFixture();
        string source = Path.Join(fixture.Workspace, "my source.gguf");
        var bytes = GgufFixture.Model(name: "never-publish-my-name");
        File.WriteAllBytes(source, bytes);
        string folder = Path.Join(fixture.Profile.Home, "models");
        var refused = await fixture.RunWith("no\n", true, "local", "stage", source);
        Assert.True(refused.Code == 0, refused.Error);
        Assert.Contains("Allow once?", refused.Error);
        Assert.Contains("declined", refused.Error);
        Assert.Empty(refused.Out);
        Assert.False(Directory.Exists(folder));
        var accepted = await fixture.RunWith("yes\n", true, "local", "stage", source);
        Assert.True(accepted.Code == 0, accepted.Error);
        Assert.Contains("SHA-256", accepted.Error);
        Assert.Contains(source, accepted.Error);
        Assert.Contains(folder, accepted.Error);
        Assert.Contains("Allow once?", accepted.Error);
        Assert.DoesNotContain("never-publish-my-name", accepted.Error);
        string path = Assert.Single(Directory.GetFiles(folder));
        Assert.Contains(path, accepted.Out);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path, fixture.Token));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(source, fixture.Token));
        var listing = await fixture.Ok("local", "list", "--format", "json");
        var row = Assert.Single(listing.Json.EnumerateArray());
        Assert.Equal(Path.GetFileName(path), row.GetProperty("fileName").GetString());
        Assert.Equal(bytes.Length, row.GetProperty("fileBytes").GetInt64());
        Assert.DoesNotContain(fixture.Root, listing.Out);
        Assert.DoesNotContain("never-publish-my-name", listing.Out);
        var other = await fixture.Ok("--profile", "other", "local", "list", "--json");
        Assert.Empty(other.Json.EnumerateArray());
        var duplicate = await fixture.RunWith("yes\n", true, "local", "stage", source);
        Assert.NotEqual(0, duplicate.Code);
        Assert.DoesNotContain("Allow once?", duplicate.Error);
        Assert.Single(Directory.GetFiles(folder));
        Assert.Empty(fixture.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true, "--yes")]
    [InlineData(true, "--json")]
    [InlineData(true, "--format", "text")]
    [InlineData(true, "--quiet")]
    [InlineData(true, "--context-window", "8192")]
    [InlineData(true, "--model", "other")]
    [InlineData(true, "--executable", "llama-server")]
    [InlineData(true, "second.gguf")]
    public async Task StagingRejectsRedirectionAndAutomaticOrLaunchOptions(bool terminal, params string[] options)
    {
        using var fixture = new CliFixture();
        var source = Path.Join(fixture.Workspace, "model.gguf");
        File.WriteAllBytes(source, GgufFixture.Model());
        var result = await fixture.RunWith("yes\n", terminal, ["local", "stage", source, .. options]);
        Assert.Equal(2, result.Code);
        Assert.Empty(result.Out);
        Assert.DoesNotContain("Allow once?", result.Error);
        Assert.False(Directory.Exists(Path.Join(fixture.Profile.Home, "models")));
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task StagingHonorsPauseWithoutBlockingListingOrCatalog()
    {
        using var fixture = new CliFixture();
        string source = Path.Join(fixture.Workspace, "model.gguf");
        File.WriteAllBytes(source, GgufFixture.Model());
        await fixture.Ok("pause");
        var rejected = await fixture.RunWith("yes\n", true, "local", "stage", source);
        Assert.NotEqual(0, rejected.Code);
        Assert.DoesNotContain("Allow once?", rejected.Error);
        Assert.Empty((await fixture.Ok("local", "list", "--json")).Json.EnumerateArray());
        Assert.NotEmpty((await fixture.Ok("local", "catalog", "--json")).Json.GetProperty("models").EnumerateArray());
        Assert.Empty(fixture.Requests);
    }
}
