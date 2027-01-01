using System.IO.Compression;
using System.Text;

namespace Hermes.Tools.Tests;

public sealed class SkillPackageTests : ToolFixture
{
    private static readonly string Guide = SkillCatalog.Template("sample", "Sample skill.", "Read references/steps.md.");
    private string Archive => Path.Join(Root, "transfer.zip");

    private string CreateArchive(params (string Path, string Content)[] items)
    {
        using var zip = ZipFile.Open(Archive, ZipArchiveMode.Create);
        foreach (var (path, content) in items)
        {
            using var stream = zip.CreateEntry(path).Open();
            stream.Write(Encoding.UTF8.GetBytes(content));
        }
        return Archive;
    }

    [Fact]
    public async Task OfficialExampleReviewIsRecheckedAtApplyAndNeverAppliesToLocalTransfers()
    {
        var catalog = new SkillCatalog(Home);
        const string example = "Example only\nX-API-Key: $VARIABLE";
        CreateArchive(("sample/SKILL.md", Guide), ("sample/references/request.md", example));
        var checks = 0;
        bool Reviewed(string name, SkillPackageFile file)
        {
            checks++;
            return name == "sample" && file.RelativePath == "references/request.md" &&
                file.Encode().AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(example));
        }

        Assert.Throws<InvalidDataException>(() => catalog.PreviewImport(Archive, "review", Token));
        Assert.Throws<InvalidDataException>(() => catalog.PreviewOfficialImport(Archive, "review", (_, _) => false, Token));
        var plan = catalog.PreviewOfficialImport(Archive, "review", Reviewed, Token);
        Assert.Contains("reviewed public files", plan.Overview);
        Assert.Equal("references/request.md", Assert.Single(plan.Files, f => f.IsReviewedExample).RelativePath);
        Assert.Equal(1, checks);
        Assert.False(Directory.Exists(Home));
        await catalog.ApplyAsync(plan, Token);
        Assert.Equal(2, checks);
        Assert.Equal(example, catalog.Read("sample", "references/request.md"));
        Assert.Throws<InvalidDataException>(() => catalog.PreviewExport("sample", Path.Join(Root, "out.skill"), Token));
    }

    [Fact]
    public async Task OfficialReviewDoesNotAllowAChangedExampleOrBypassPackageValidation()
    {
        var catalog = new SkillCatalog(Home);
        const string example = "X-API-Key: $VARIABLE";
        CreateArchive(("sample/SKILL.md", Guide), ("sample/references/request.md", example));
        var plan = catalog.PreviewOfficialImport(Archive, "review", (_, f) => f.Content == example, Token);
        File.Delete(Archive);
        CreateArchive(("sample/SKILL.md", Guide), ("sample/references/request.md", example + " changed"));
        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.ApplyAsync(plan, Token));
        Assert.False(Directory.Exists(plan.DestinationPath));
        File.Delete(Archive);
        CreateArchive(("sample/SKILL.md", Guide), ("sample/../request.md", example));
        Assert.Throws<InvalidDataException>(() => catalog.PreviewOfficialImport(Archive, "review", (_, _) => true, Token));
        Assert.False(File.Exists(Path.Join(Home, "skills", "review", "request.md")));
    }

    [Fact]
    public async Task FolderPreviewIsReadOnlyAndTransferPreservesRelativeTextWithoutRunningScripts()
    {
        var catalog = new SkillCatalog(Home);
        var source = Seed("skills/review/sample/SKILL.md", Guide);
        var marker = Path.Join(Root, "should-never-exist");
        var script = $"#!/bin/sh\nprintf executed > '{marker}'";
        Seed("skills/review/sample/scripts/demo.sh", script);
        var reference = Seed("skills/review/sample/references/steps.md", "");
        var original = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("One\r\nTwo\r\n")).ToArray();
        await File.WriteAllBytesAsync(reference, original, Token);
        Seed("skills/review/sample/templates/nested/example.yaml", "title: Example");
        Seed("skills/review/sample/LICENSE.md", "Example license terms.");

        var preview = catalog.PreviewImport(source, cancellationToken: Token);
        Assert.Equal("sample", preview.Name);
        Assert.Equal("review", preview.Category);
        Assert.Equal("Sample skill.", preview.Description);
        Assert.Equal(source, preview.SourcePath);
        Assert.Equal(Path.Join(Home, "skills", "review", "sample"), preview.DestinationPath);
        Assert.False(preview.IsExport);
        Assert.False(preview.ShadowsBundled);
        Assert.Equal(5, preview.Files.Count);
        Assert.Contains("includes scripts", preview.Summary);
        Assert.StartsWith(preview.Overview, preview.Summary);
        Assert.DoesNotContain("scripts/demo.sh", preview.Overview);
        Assert.Contains("scripts/demo.sh", preview.Summary);
        Assert.Equal(script, Assert.Single(preview.Files, file => file.RelativePath == "scripts/demo.sh").Content);
        Assert.Equal(Directory.EnumerateFiles(Path.GetDirectoryName(source)!, "*", SearchOption.AllDirectories)
            .Sum(path => new FileInfo(path).Length), preview.TotalBytes);
        Assert.False(Directory.Exists(Home));
        Assert.False(File.Exists(marker));

        await catalog.ApplyAsync(preview, Token);
        Assert.Equal(Guide, catalog.Read("review/sample"));
        Assert.Equal(script, catalog.Read("sample", "scripts/demo.sh"));
        Assert.Equal("title: Example", catalog.Read("sample", "templates/nested/example.yaml"));
        var installed = Path.Join(preview.DestinationPath, "references", "steps.md");
        Assert.Equal(original, await File.ReadAllBytesAsync(installed, Token));
        if (!OperatingSystem.IsWindows())
        {
            var installedScript = Path.Join(preview.DestinationPath, "scripts", "demo.sh");
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(installedScript));
        }
        Assert.False(File.Exists(marker));
        Assert.Throws<IOException>(() => catalog.PreviewImport(source, "second", Token));
        await Assert.ThrowsAsync<IOException>(() => catalog.ApplyAsync(preview, Token));
    }

    [Fact]
    public async Task LocalArchiveRoundTripRetainsCategoryContentsAndLicense()
    {
        var catalog = new SkillCatalog(Home);
        var main = Seed("sample/SKILL.md", Guide);
        Seed("sample/references/steps.md", "1. Read the guide.");
        Seed("sample/LICENSE.md", "Local license.");
        await catalog.ApplyAsync(catalog.PreviewImport(Path.GetDirectoryName(main)!, "review", Token), Token);
        var destination = Path.Join(Root, "skill transfer.skill");
        var export = catalog.PreviewExport("review/sample", destination, Token);
        Assert.True(export.IsExport);
        Assert.False(File.Exists(destination));
        await catalog.ApplyAsync(export, Token);
        using (var zip = ZipFile.OpenRead(destination))
        {
            Assert.Equal(3, zip.Entries.Count);
            Assert.NotNull(zip.GetEntry("review/sample/SKILL.md"));
            Assert.NotNull(zip.GetEntry("review/sample/references/steps.md"));
            Assert.NotNull(zip.GetEntry("review/sample/LICENSE.md"));
            Assert.All(zip.Entries, entry => Assert.Equal(0x8180, (entry.ExternalAttributes >> 16) & 0xFFFF));
        }
        var recipient = new SkillCatalog(Path.Join(Root, "profiles", "other"));
        var import = recipient.PreviewImport(destination, cancellationToken: Token);
        Assert.Equal("review", import.Category);
        Assert.Equal(export.Files, import.Files);
        Assert.Equal("override", recipient.PreviewImport(destination, "override", Token).Category);
        await recipient.ApplyAsync(import, Token);
        Assert.Equal(Guide, recipient.Read("review/sample"));
        Assert.Equal("1. Read the guide.", recipient.Read("sample", "references/steps.md"));
        Assert.Equal("Local license.", await File.ReadAllTextAsync(Path.Join(import.DestinationPath, "LICENSE.md"), Token));
        Assert.Throws<IOException>(() => catalog.PreviewExport("sample", destination, Token));
    }

    [Fact]
    public async Task BundledExportIncludesReferencesAndImportReportsTheLocalOverride()
    {
        var catalog = new SkillCatalog(Home);
        var export = catalog.PreviewExport("hermes-agent", Archive, Token);
        Assert.Contains(export.Files, file => file.RelativePath == "references/webhooks.md");
        Assert.Contains(export.Files, file => file.RelativePath == "templates/skin.yaml");
        var expected = catalog.Read("hermes-agent", "references/webhooks.md");
        await catalog.ApplyAsync(export, Token);
        Assert.False(Directory.Exists(Home));
        var import = catalog.PreviewImport(Archive, cancellationToken: Token);
        Assert.True(import.ShadowsBundled);
        Assert.Contains("precedence", import.Summary);
        Assert.Equal(export.Files, import.Files);
        await catalog.ApplyAsync(import, Token);
        Assert.False(Assert.Single(catalog.List(), item => item.Name == "hermes-agent").IsBundled);
        Assert.Equal(expected, catalog.Read("hermes-agent", "references/webhooks.md"));
        await catalog.DeleteAsync("hermes-agent", Token);
        Assert.True(Assert.Single(catalog.List(), item => item.Name == "hermes-agent").IsBundled);
        Assert.Equal(expected, catalog.Read("hermes-agent", "references/webhooks.md"));
    }

    [Fact]
    public void EveryBundledGuideOnThisPlatformCanBePreviewedWithAllItsFiles()
    {
        var catalog = new SkillCatalog(Home);
        foreach (var item in catalog.List())
        {
            var preview = catalog.PreviewExport(item.Name, Archive, Token);
            Assert.Equal(Directory.EnumerateFiles(Path.GetDirectoryName(item.Path)!, "*", SearchOption.AllDirectories).Count(),
                preview.Files.Count);
            Assert.Equal(catalog.Read(item.Name), Assert.Single(preview.Files, file => file.RelativePath == "SKILL.md").Content);
        }
        Assert.False(File.Exists(Archive));
        Assert.False(Directory.Exists(Home));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("sample/", null)]
    [InlineData("testing/sample/", "testing")]
    [InlineData("skills/testing/sample/", "testing")]
    public async Task CommonArchiveLayoutsPreserveRelativeReferences(string prefix, string? category)
    {
        var path = CreateArchive((prefix + "SKILL.md", Guide), (prefix + "references/", ""),
            (prefix + "references/steps.md", "Run tests."));
        var catalog = new SkillCatalog(Home);
        var preview = catalog.PreviewImport(path, cancellationToken: Token);
        Assert.Equal(category, preview.Category);
        await catalog.ApplyAsync(preview, Token);
        Assert.Equal("Run tests.", catalog.Read("sample", "references/steps.md"));
    }

    [Fact]
    public async Task StaleFilesProfileChangesAndNewDestinationsCancelTheTransfer()
    {
        var source = Seed("sample/SKILL.md", Guide);
        var resource = Seed("sample/references/steps.md", "Original");
        var catalog = new SkillCatalog(Home);
        var import = catalog.PreviewImport(source, cancellationToken: Token);
        var other = new SkillCatalog(Path.Join(Root, "profiles", "other"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await other.ApplyAsync(import, Token));
        await File.WriteAllTextAsync(resource, "Changed", Token);
        await Assert.ThrowsAsync<IOException>(() => catalog.ApplyAsync(import, Token));
        Assert.False(Directory.Exists(import.DestinationPath));

        await catalog.ApplyAsync(catalog.PreviewImport(source, cancellationToken: Token), Token);
        var export = catalog.PreviewExport("sample", Archive, Token);
        await File.WriteAllTextAsync(Path.Join(export.SourcePath, "references", "extra.md"), "New", Token);
        await Assert.ThrowsAsync<IOException>(() => catalog.ApplyAsync(export, Token));
        Assert.False(File.Exists(Archive));
        export = catalog.PreviewExport("sample", Archive, Token);
        await File.WriteAllTextAsync(Archive, "Existing data", Token);
        await Assert.ThrowsAsync<IOException>(() => catalog.ApplyAsync(export, Token));
        Assert.Equal("Existing data", await File.ReadAllTextAsync(Archive, Token));
    }

    [Fact]
    public async Task CancellationPreservesReadOnlyPreviewAndDestination()
    {
        var catalog = new SkillCatalog(Home);
        var source = Seed("sample/SKILL.md", Guide);
        var preview = catalog.PreviewImport(source, cancellationToken: Token);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        Assert.ThrowsAny<OperationCanceledException>(() => catalog.PreviewImport(source, cancellationToken: cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.ApplyAsync(preview, cts.Token));
        Assert.False(Directory.Exists(Home));
    }

    [Theory]
    [InlineData("../outside.md")]
    [InlineData("references/../../outside.md")]
    [InlineData("references\\outside.md")]
    [InlineData("/absolute.md")]
    [InlineData("C:/absolute.md")]
    [InlineData("references/notes.md:extra")]
    [InlineData("references/.env")]
    [InlineData("references/.ssh/id_rsa")]
    [InlineData("references/CON.md")]
    [InlineData("references/file.")]
    [InlineData("references/\u202Efile.md")]
    [InlineData("references/sub//file.md")]
    [InlineData("references/private.key")]
    [InlineData("SKILL.md")]
    [InlineData("second/SKILL.md")]
    public void RejectsUnportableProtectedEscapingAndDuplicateArchivePaths(string bad)
    {
        var source = CreateArchive(("SKILL.md", Guide), (bad, "Invalid entry."));
        Assert.Throws<InvalidDataException>(() => new SkillCatalog(Home).PreviewImport(source, cancellationToken: Token));
        Assert.False(Directory.Exists(Home));
    }

    [Theory]
    [InlineData("references/path.md", "references/PATH.md")]
    [InlineData("references/sub/a.md", "references/Sub/b.md")]
    [InlineData("references/sub", "references/sub/notes.md")]
    [InlineData("references/\u00e9.md", "references/e\u0301.md")]
    public void RejectsDirectoryAndFilenameAliases(string first, string second)
    {
        var source = CreateArchive(("SKILL.md", Guide), (first, "One"), (second, "Two"));
        Assert.Throws<InvalidDataException>(() => new SkillCatalog(Home).PreviewImport(source, cancellationToken: Token));
    }

    [Theory]
    [InlineData(0xA000)]
    [InlineData(0x1000)]
    [InlineData(0x6000)]
    [InlineData(0x4000)]
    public void RejectsZipLinksSpecialFilesAndDisguisedDirectories(int type)
    {
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("SKILL.md");
            entry.ExternalAttributes = type << 16;
            using var stream = entry.Open();
            stream.Write(Encoding.UTF8.GetBytes(Guide));
        }
        Assert.Throws<InvalidDataException>(() => new SkillCatalog(Home).PreviewImport(Archive, cancellationToken: Token));
    }

    [Fact]
    public void RejectsDirectoryLinksWithinAndAboveTheSelectedSkill()
    {
        if (OperatingSystem.IsWindows()) return;
        var source = Seed("sample/SKILL.md", Guide);
        var catalog = new SkillCatalog(Home);
        var alias = Directory.CreateSymbolicLink(Path.Join(Root, "alias"), Workspace);
        Assert.Throws<UnauthorizedAccessException>(() => catalog.PreviewImport(Path.Join(alias.FullName, "sample"), cancellationToken: Token));
        Directory.CreateSymbolicLink(Path.Join(Workspace, "sample", "references"), Root);
        Assert.Throws<UnauthorizedAccessException>(() => catalog.PreviewImport(source, cancellationToken: Token));
        Assert.Throws<UnauthorizedAccessException>(() => catalog.PreviewExport("hermes-agent", Path.Join(alias.FullName, "output.zip"), Token));
        Assert.False(Directory.Exists(Home));
    }

    [Theory]
    [InlineData("no metadata")]
    [InlineData("---\nname: different\ndescription: Hello\n---\n\nBody")]
    [InlineData("---\nname: sample\ndescription: Hello\nplatforms: [unsupported]\n---\n\nBody")]
    [InlineData("---\nname: sample\ndescription: Hello\n---\n")]
    public void InvalidHeadersAndPlatformsCannotBeInstalled(string content)
    {
        var source = CreateArchive(("sample/SKILL.md", content));
        Assert.Throws<ArgumentException>(() => new SkillCatalog(Home).PreviewImport(source, cancellationToken: Token));
    }

    [Fact]
    public void RejectsEscapedControlCharactersInDecodedDescriptions()
    {
        var source = CreateArchive(("SKILL.md", SkillCatalog.Template("sample", "Hidden\u001Bcontrol", "Body.")));
        Assert.Throws<InvalidDataException>(() => new SkillCatalog(Home).PreviewImport(source, cancellationToken: Token));
        Assert.False(Directory.Exists(Home));
    }

    [Fact]
    public void RejectsCorruptArchiveContentsBeforePreview()
    {
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Create))
        {
            using var stream = zip.CreateEntry("SKILL.md", CompressionLevel.NoCompression).Open();
            stream.Write(Encoding.UTF8.GetBytes(Guide));
        }
        var bytes = File.ReadAllBytes(Archive);
        var offset = bytes.AsSpan().IndexOf("Sample skill."u8);
        Assert.True(offset > 0);
        bytes[offset] = (byte)'Y';
        File.WriteAllBytes(Archive, bytes);
        Assert.Throws<InvalidDataException>(() => new SkillCatalog(Home).PreviewImport(Archive, cancellationToken: Token));
        Assert.False(Directory.Exists(Home));
    }

    [Fact]
    public void TheFullPortableArchivePathIncludesTheCategoryAndSkillName()
    {
        var segment = new string('a', 250);
        var path = $"references/{segment}/{segment}";
        var source = CreateArchive(("SKILL.md", Guide), (path, "Long path"));
        Assert.Throws<InvalidDataException>(() => new SkillCatalog(Home).PreviewImport(source, "testing", Token));
        Assert.False(Directory.Exists(Home));
    }

    [Fact]
    public void UnknownFilesAndMultipleSourceFoldersCannotBeSmuggledIntoAnImport()
    {
        var catalog = new SkillCatalog(Home);
        var source = CreateArchive(("sample/SKILL.md", Guide), ("other/references/stowaway.md", "Extra"));
        Assert.Throws<InvalidDataException>(() => catalog.PreviewImport(source, cancellationToken: Token));
        File.Delete(source);
        CreateArchive(("sample/SKILL.md", Guide), ("sample/unrelated.md", "Other"));
        Assert.Throws<UnauthorizedAccessException>(() => catalog.PreviewImport(source, cancellationToken: Token));
        Assert.False(Directory.Exists(Home));
    }

    [Theory]
    [InlineData("token=sensitive-example")]
    [InlineData("data\u0000data")]
    [InlineData("data\u001B[1m")]
    public void RefusesSecretOrBinaryResourcesWithoutLeakingContents(string text)
    {
        var source = CreateArchive(("SKILL.md", Guide), ("references/guide.md", text));
        var error = Assert.Throws<InvalidDataException>(() => new SkillCatalog(Home).PreviewImport(source, cancellationToken: Token));
        Assert.DoesNotContain(text, error.Message);
        Assert.False(Directory.Exists(Home));
    }

    [Theory]
    [InlineData(1, 262145)]
    [InlineData(16, 262144)]
    [InlineData(512, 1)]
    [InlineData(511, 1)]
    public void BoundsBothEntryCountAndExpandedBytes(int count, int size)
    {
        var repeated = new string('a', size);
        var entries = Enumerable.Range(0, count).Select(i => ($"references/file-{i}.md", repeated));
        var source = CreateArchive([("SKILL.md", Guide), .. entries]);
        Assert.Throws<InvalidDataException>(() => new SkillCatalog(Home).PreviewImport(source, cancellationToken: Token));
        Assert.False(Directory.Exists(Home));
    }
}
