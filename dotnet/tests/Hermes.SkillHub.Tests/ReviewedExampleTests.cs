using System.Text;
using Hermes.Tools;

namespace Hermes.SkillHub.Tests;

public sealed partial class OfficialSkillHubTests
{
    private const string Example = "official/media/gif-search";

    private byte[] LoadExample()
    {
        // Original optional-skills/media/gif-search/SKILL.md at CatalogRevision, including synthetic placeholders.
        using var source = typeof(OfficialSkillHubTests).Assembly.GetManifestResourceStream("gif-search.md");
        using var reader = new StreamReader(source!);
        var guide = Encoding.UTF8.GetBytes(reader.ReadToEnd().ReplaceLineEndings("\n"));
        _files["SKILL.md"] = guide;
        _send = (url, _) => Repository(url, "optional-skills/media/gif-search");
        return guide;
    }

    [Fact]
    public async Task OnlyVerifiedOfficialExamplesCanPassTheCredentialWarning()
    {
        var bytes = LoadExample();
        using var hub = Open();
        var input = Directory.CreateDirectory(Path.Join(_home.FullName, "gif-search"));
        File.WriteAllBytes(Path.Join(input.FullName, "SKILL.md"), bytes);
        var error = Assert.Throws<InvalidDataException>(() => Catalog.PreviewImport(input.FullName, "media", TestToken));
        Assert.Contains("credentials", error.Message);
        var preview = await hub.PreviewAsync(Example, TestToken);
        var file = Assert.Single(preview.Files);
        Assert.Contains("credential check flagged SKILL.md", preview.Overview);
        Assert.Contains("your_key_here", file.Content);
        Assert.True(preview.Package.ReviewedExample("gif-search", file));
        Assert.False(preview.Package.ReviewedExample("different", file));
        Assert.False(preview.Package.ReviewedExample("gif-search", file with { RelativePath = "references/guide.md" }));
        Assert.False(preview.Package.ReviewedExample("gif-search", file with { Content = file.Content + " " }));
        var sameBytes = new Dictionary<string, string> { ["SKILL.md"] = VerifiedPackage.Hash(bytes) };
        var other = new VerifiedPackage(preview.Skill with { Identifier = "official/other/gif-search" }, [], sameBytes);
        Assert.False(other.ReviewedExample("gif-search", file));
        Assert.True(await hub.InstallAsync(preview, Accept, TestToken));
        Assert.Equal(bytes, File.ReadAllBytes(Path.Join(preview.DestinationPath, "SKILL.md")));
    }

    [Theory]
    [InlineData("changed byte")]
    [InlineData("added file")]
    [InlineData("added BOM")]
    public async Task AManifestChangeRestoresTheStrictCredentialCheck(string change)
    {
        var guide = LoadExample();
        using var hub = Open();
        if (change == "changed byte") guide[^1] = (byte)' ';
        if (change == "added file") _files["README.md"] = "Read me"u8.ToArray();
        if (change == "added BOM") _files["SKILL.md"] = [.. Encoding.UTF8.Preamble, .. guide];
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => hub.PreviewAsync(Example, TestToken));
        Assert.Contains("credentials", error.Message);
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }
}
