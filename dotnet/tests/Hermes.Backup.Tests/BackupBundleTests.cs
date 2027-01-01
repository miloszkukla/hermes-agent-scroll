using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Hermes.Application;
using Hermes.Tools;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    private const string BundleFile = "skill-bundles/weekly.yml";
    private const string BundleYaml = "\uFEFFname: Weekly Evidence\n" +
        "skills:\n  - notes/sample\n  - unavailable-guide\n  - quick-check\n" +
        "description: private description\ninstruction: |-\n  First private step.\n  Second private step.\n";

    [Fact]
    public void BundlesKeepExactBytesAndMemberOrderWithoutLoadingOrRunningGuides()
    {
        var source = Source;
        Write("skills/notes/sample/SKILL.md", SkillCatalog.Template("sample", "Offline", "Sample"));
        Write("skills/quick-check/SKILL.md", SkillCatalog.Template("quick-check", "Offline", "Check"));
        var first = Write(BundleFile, BundleYaml);
        var second = Write("skill-bundles/second.yaml", "skills: [quick-check, notes/sample]\n");
        Write("skill-bundles/private.json", "other profile data");
        Write("skill-bundles/nested/hidden.yaml", "invalid nested data");
        var plan = ProfileBackup.Preview(source, Archive, Token);
        Assert.Equal(2, plan.Skills);
        Assert.Equal(2, plan.Bundles);
        Assert.Contains(BundleFile, plan.Files);
        Assert.Contains("skill-bundles/second.yaml", plan.Files);
        Assert.DoesNotContain(plan.Files, name => name.Contains("private") || name.Contains("nested"));
        Assert.Contains(plan.Warnings, warning => warning.Contains("bundle"));
        AssertPrivate(plan);
        Assert.False(File.Exists(Archive));
        ProfileBackup.Create(plan, Token);
        var review = ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token);
        Assert.Equal(2, review.Bundles);
        AssertPrivate(review);
        Assert.False(Directory.Exists(Restored));
        var copy = ProfileBackup.Restore(review, Token);
        Assert.Equal(AccessMode.Chat, copy.Load().Access);
        Assert.Equal(File.ReadAllBytes(first), File.ReadAllBytes(Path.Combine(copy.Home, BundleFile)));
        Assert.Equal(File.ReadAllBytes(second), File.ReadAllBytes(Path.Combine(copy.Home, "skill-bundles/second.yaml")));
        var catalog = new SkillBundleCatalog(copy.Home);
        var bundle = Assert.IsType<SkillBundleInfo>(catalog.ResolveCommand("/weekly_evidence"));
        Assert.Equal(["notes/sample", "unavailable-guide", "quick-check"], bundle.Skills);
        Assert.Equal("private description", bundle.Description);
        Assert.Equal("First private step.\nSecond private step.", bundle.Instruction);
        Assert.Equal(["quick-check", "notes/sample"], catalog.Get("second")!.Skills);
        Assert.Empty(catalog.Issues);
        Assert.False(File.Exists(Path.Combine(copy.Home, "skills/.usage.json")));
        Assert.False(File.Exists(copy.SessionsPath));
        Assert.False(File.Exists(Path.Combine(copy.Home, "skill-bundles/private.json")));

        static void AssertPrivate(BackupPreview preview)
        {
            var text = JsonSerializer.Serialize(preview);
            Assert.DoesNotContain("Weekly Evidence", text);
            Assert.DoesNotContain("unavailable-guide", text);
            Assert.DoesNotContain("private description", text);
            Assert.DoesNotContain("private step", text);
        }
    }

    [Fact]
    public void ArchivesWithoutBundlesRemainValidAndDoNotCreateACatalog()
    {
        SaveExample();
        var plan = ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token);
        Assert.Equal(0, plan.Bundles);
        Assert.DoesNotContain(plan.Files, file => file.StartsWith("skill-bundles/", StringComparison.Ordinal));
        var copy = ProfileBackup.Restore(plan, Token);
        Assert.False(Directory.Exists(Path.Combine(copy.Home, "skill-bundles")));
    }

    [Theory]
    [InlineData("name: first\nname: second\nskills: [one]")]
    [InlineData("skills: [one]\nskills: [two]")]
    [InlineData("name: invalid\nskills: [unfinished")]
    [InlineData("skills: []")]
    [InlineData("skills: [../outside]")]
    [InlineData("skills: [one]\nscript: ./never-run")]
    [InlineData("skills: [&first one, *first]")]
    [InlineData("skills: [one]\n---\nskills: [two]")]
    [InlineData("name: backup\nskills: [one]")]
    [InlineData("name: help\nskills: [one]")]
    public void ARejectedDefinitionStopsBackupAndRestoreEvenWithACorrectManifest(string yaml)
    {
        var file = Write(BundleFile, yaml);
        Assert.Throws<InvalidDataException>(() => ProfileBackup.Preview(Source, Archive, Token));
        Assert.False(File.Exists(Archive));
        File.WriteAllText(file, BundleYaml);
        SaveExample();
        ReplacePayload(BundleFile, Encoding.UTF8.GetBytes(yaml));
        Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        Assert.False(Directory.Exists(Restored));
    }

    [Fact]
    public void BothDirectionsRejectDuplicateCommandsEvenUnderDifferentFileNames()
    {
        Write(BundleFile, BundleYaml);
        const string other = "skill-bundles/alternate.yaml", conflict = "name: WEEKLY_evidence\nskills: [two]";
        var path = Write(other, conflict);
        Assert.Throws<InvalidDataException>(() => ProfileBackup.Preview(Source, Archive, Token));
        Assert.False(File.Exists(Archive));
        File.WriteAllText(path, "name: alternate\nskills: [two]");
        SaveExample();
        ReplacePayload(other, Encoding.UTF8.GetBytes(conflict));
        Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        Assert.False(Directory.Exists(Restored));
    }

    [Theory]
    [InlineData("skill-bundles/.hidden.yaml")]
    [InlineData("skill-bundles/con.yml")]
    [InlineData("skill-bundles/other/name.yaml")]
    [InlineData("skill-bundles/../outside.yaml")]
    [InlineData("skill-bundles/private.yaml:other.yml")]
    [InlineData("skill-bundles/back\\slash.yaml")]
    [InlineData("skill-bundles/mark\u202eyaml.yaml")]
    [InlineData("skill-bundles/run.sh")]
    public void AnUnsafeBundlePathNeverExtracts(string path)
    {
        SaveExample();
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Update)) zip.CreateEntry(path);
        Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        Assert.False(Directory.Exists(Restored));
    }

    [Fact]
    public void PlatformFilenameCollisionsAreRejectedBeforeExtraction()
    {
        Write(BundleFile, BundleYaml);
        SaveExample();
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Update)) zip.CreateEntry("skill-bundles/WEEKLY.yml");
        var error = Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        Assert.Contains("conflicting", error.Message);
        Assert.False(Directory.Exists(Restored));
    }

    [Theory]
    [InlineData(".hidden.yaml")]
    [InlineData("con.yml")]
    [InlineData("unsafe\u202e.yaml")]
    public void UnsafeLocalFilenamesCannotBeSilentlyOmitted(string name)
    {
        if (OperatingSystem.IsWindows() && name == "con.yml") return;
        Write("skill-bundles/" + name, BundleYaml);
        Assert.Throws<InvalidDataException>(() => ProfileBackup.Preview(Source, Archive, Token));
        Assert.False(File.Exists(Archive));
    }

    [Fact]
    public void LinkedFoldersAndFilesAndArchiveSymlinksAreRejected()
    {
        Write(BundleFile, BundleYaml);
        SaveExample();
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Update))
            zip.GetEntry(BundleFile)!.ExternalAttributes = 0xa000 << 16;
        Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        Assert.False(Directory.Exists(Restored));
        if (OperatingSystem.IsWindows()) return;
        File.Delete(Archive);
        string folder = Path.Combine(Source.Home, "skill-bundles");
        string outside = Path.Combine(_root.FullName, "other");
        Directory.Move(folder, outside);
        Directory.CreateSymbolicLink(folder, outside);
        Assert.Throws<UnauthorizedAccessException>(() => ProfileBackup.Preview(Source, Archive, Token));
        Directory.Delete(folder);
        Directory.CreateDirectory(folder);
        File.CreateSymbolicLink(Path.Combine(Source.Home, BundleFile), Path.Combine(outside, "weekly.yml"));
        Assert.Throws<UnauthorizedAccessException>(() => ProfileBackup.Preview(Source, Archive, Token));
        Assert.Equal(BundleYaml, Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(outside, "weekly.yml"))));
        Assert.False(File.Exists(Archive));
    }

    [Fact]
    public void CatalogAndFileLimitsApplyBeforeWritingAnyArchive()
    {
        for (int i = 0; i < 257; i++) Write($"skill-bundles/example-{i}.yml", "skills: [sample]");
        Assert.Throws<InvalidDataException>(() => ProfileBackup.Preview(Source, Archive, Token));
        Assert.False(File.Exists(Archive));
    }

    [Fact]
    public void OversizedAndInvalidUtf8FilesNeverPassPreviewOrRestore()
    {
        var path = Write(BundleFile, BundleYaml);
        SaveExample();
        foreach (byte[] bytes in new[] { new byte[32 * 1024 + 1], new byte[] { 0xC0, 0xAF } })
        {
            ReplacePayload(BundleFile, bytes);
            Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
            Assert.False(Directory.Exists(Restored));
            File.WriteAllBytes(path, bytes);
            Assert.Throws<InvalidDataException>(() => ProfileBackup.Preview(Source, Archive + ".new.zip", Token));
            Assert.False(File.Exists(Archive + ".new.zip"));
        }
    }

    [Fact]
    public void AChangeAfterEitherPreviewRequiresFreshReviewAndNeverPublishesPartialData()
    {
        string path = Write(BundleFile, BundleYaml);
        var plan = ProfileBackup.Preview(Source, Archive, Token);
        var clock = File.GetLastWriteTimeUtc(path);
        var edited = BundleYaml.Replace("private description", "changed description");
        File.WriteAllText(path, edited);
        File.SetLastWriteTimeUtc(path, clock);
        Assert.Throws<InvalidOperationException>(() => ProfileBackup.Create(plan, Token));
        Assert.False(File.Exists(Archive));
        SaveExample();
        var restore = ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token);
        ReplacePayload(BundleFile, Encoding.UTF8.GetBytes(BundleYaml));
        Assert.Throws<InvalidOperationException>(() => ProfileBackup.Restore(restore, Token));
        Assert.False(Directory.Exists(Restored));
        Assert.Equal(edited, Encoding.UTF8.GetString(File.ReadAllBytes(path)));
    }

    [Fact]
    public void TheCurrentWindowRechecksTemporaryKeysWithoutPuttingThemInThePlan()
    {
        const string temporary = "window-only-river";
        using var host = new AgentHost(Source);
        Write(BundleFile, BundleYaml + "# " + temporary + "\n");
        var plan = ProfileBackup.Preview(host.Profile, Archive, Token, liveBundles: host.Bundles);
        Assert.DoesNotContain(temporary, JsonSerializer.Serialize(plan));
        host.ConfigureTemporary(host.Settings, temporary);
        var error = Assert.Throws<InvalidDataException>(() => ProfileBackup.Create(plan, Token));
        Assert.DoesNotContain(temporary, error.ToString());
        Assert.Throws<InvalidDataException>(() =>
            ProfileBackup.Preview(host.Profile, Archive, Token, liveBundles: host.Bundles));
        Assert.False(File.Exists(Archive));
    }

    [Fact]
    public void AnUnrelatedCatalogOrAReplacedProfileCannotSupplyTheLiveCheck()
    {
        var source = Source;
        var unrelated = new SkillBundleCatalog(Path.Combine(_root.FullName, "other"));
        Assert.Throws<ArgumentException>(() => ProfileBackup.Preview(source, Archive, Token, liveBundles: unrelated));
        Write(BundleFile, BundleYaml);
        var plan = ProfileBackup.Preview(source, Archive, Token, liveBundles: new SkillBundleCatalog(source.Home));
        Directory.Move(source.Home, Path.Combine(_root.FullName, "prior"));
        Write(BundleFile, BundleYaml);
        Assert.Throws<InvalidOperationException>(() => ProfileBackup.Create(plan, Token));
        Assert.False(File.Exists(Archive));
    }

    [Fact]
    public void ConfiguredCredentialsAreRecheckedOnApplyAndNeverEchoed()
    {
        string key = "HERMES_BACKUP_TEST_" + Guid.NewGuid().ToString("N");
        const string value = "synthetic-otter-river";
        Source.Save(new Preferences { KeyVariable = key });
        string path = Write(BundleFile, BundleYaml + "# " + value + "\n");
        var plan = ProfileBackup.Preview(Source, Archive, Token, liveBundles: new SkillBundleCatalog(Source.Home));
        try
        {
            Environment.SetEnvironmentVariable(key, value);
            var failure = Assert.Throws<InvalidDataException>(() => ProfileBackup.Create(plan, Token));
            Assert.DoesNotContain(value, failure.ToString());
            File.WriteAllText(path, "skills: [sample]\ninstruction: \"synthetic-otter-\\u0072iver\"");
            Assert.Throws<InvalidDataException>(() => ProfileBackup.Preview(Source, Archive, Token));
            const string quoted = "synthetic-otter-\"river";
            Environment.SetEnvironmentVariable(key, quoted);
            File.WriteAllText(path, BundleYaml + "# " + JsonSerializer.Serialize(quoted) + "\n");
            Assert.Throws<InvalidDataException>(() => ProfileBackup.Preview(Source, Archive, Token));
            Assert.False(File.Exists(Archive));
        }
        finally { Environment.SetEnvironmentVariable(key, null); }
    }
}
