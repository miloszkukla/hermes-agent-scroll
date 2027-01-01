using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hermes.Application;
using Hermes.Storage;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    [Theory]
    [InlineData("../escape.md")]
    [InlineData("/outside.sql")]
    [InlineData("skills/../../escape/SKILL.md")]
    [InlineData("skills\\sample\\SKILL.md")]
    [InlineData("skills/con/SKILL.md")]
    [InlineData("skills/example/run.sh")]
    [InlineData("Skills/sample/SKILL.md")]
    [InlineData("settings.json")]
    [InlineData("manifest.json")]
    [InlineData("SOUL.md")]
    [InlineData("messaging.db")]
    [InlineData("conversations.db-wal")]
    [InlineData("conversations.db.hermes-retention")]
    [InlineData("leases/retention-clients")]
    [InlineData(".retention/clients")]
    [InlineData("retention.json")]
    [InlineData("curator/policy.json")]
    [InlineData("curator/archives/package/SKILL.md")]
    [InlineData("auth.json")]
    [InlineData(".env")]
    public void UnsupportedOrDuplicateZipMembersAreRejectedBeforeRestore(string name)
    {
        SaveExample();
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Update))
            zip.CreateEntry(name);
        Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        Assert.False(Directory.Exists(Restored));
        Assert.False(File.Exists(Path.Combine(_root.FullName, "escape.md")));
    }

    [Theory]
    [InlineData(0xa000)]
    [InlineData(0x4000)]
    [InlineData(0x1000)]
    public void SymlinkDirectoryOrDeviceAttributesAreRejected(int kind)
    {
        SaveExample();
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Update))
            zip.GetEntry("SOUL.md")!.ExternalAttributes = kind << 16;
        Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        Assert.False(Directory.Exists(Restored));
    }

    [Fact]
    public void DataWithMatchingLengthButDifferentChecksumFailsInspection()
    {
        SaveExample();
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Update))
        {
            using var stream = zip.GetEntry("SOUL.md")!.Open();
            stream.WriteByte((byte)'X');
        }
        Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        Assert.False(Directory.Exists(Restored));
    }

    [Fact]
    public void ArchiveAndProfileChangesInvalidateTheirPreviewsAndNeverPublishPartialResults()
    {
        var source = Source;
        source.SaveIdentity("before", null);
        var plan = ProfileBackup.Preview(source, Archive, Token);
        source.SaveIdentity("after", "before");
        Assert.Throws<InvalidOperationException>(() => ProfileBackup.Create(plan, Token));
        Assert.False(File.Exists(Archive));
        ProfileBackup.Create(ProfileBackup.Preview(source, Archive, Token), Token);
        var restore = ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token);
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Update))
            zip.CreateEntry("unsupported");
        Assert.Throws<InvalidOperationException>(() => ProfileBackup.Restore(restore, Token));
        Assert.False(Directory.Exists(Restored));
        Assert.Throws<ArgumentException>(() => ProfileBackup.Restore(plan, Token));
        Assert.Throws<ArgumentException>(() => ProfileBackup.Create(restore, Token));
    }

    [Fact]
    public void NoOverwriteEvenWhenTheTargetAppearsAfterConfirmation()
    {
        var profile = Source;
        profile.SaveIdentity("Synthetic", null);
        var export = ProfileBackup.Preview(profile, Archive, Token);
        File.WriteAllBytes(Archive, [1, 2, 3]);
        Assert.Throws<IOException>(() => ProfileBackup.Create(export, Token));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Archive));
        File.Delete(Archive);
        ProfileBackup.Create(export, Token);
        var restore = ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token);
        var existing = new Profile(Restored, "copy");
        existing.SaveIdentity("Existing", null);
        Assert.Throws<InvalidOperationException>(() => ProfileBackup.Restore(restore, Token));
        Assert.Equal("Existing", existing.ReadIdentity());
        Assert.False(File.Exists(existing.SettingsPath));
        Assert.Throws<InvalidOperationException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        Assert.Throws<InvalidOperationException>(() => ProfileBackup.Preview(profile, Path.Combine(profile.Home, "self.zip"), Token));
        Assert.Throws<ArgumentException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "../copy", Token));
        Assert.Throws<ArgumentException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "con", Token));
    }

    [Fact]
    public void LinksInSourceArchiveOrDestinationCannotRedirectAnOperation()
    {
        if (OperatingSystem.IsWindows()) return;
        var source = Source;
        var outside = Path.Combine(_root.FullName, "outside.md");
        File.WriteAllText(outside, "unrelated");
        File.CreateSymbolicLink(source.IdentityPath, outside);
        Assert.Throws<UnauthorizedAccessException>(() => ProfileBackup.Preview(source, Archive, Token));
        File.Delete(source.IdentityPath);
        using var store = new SessionStore(source.SessionsPath, source.Name);
        store.Create("Demo");
        File.CreateSymbolicLink(source.SessionsPath + "-journal", outside);
        Assert.Throws<UnauthorizedAccessException>(() => ProfileBackup.Preview(source, Archive, Token));
        File.Delete(source.SessionsPath + "-journal");
        SaveExample();
        string linked = Path.Combine(_root.FullName, "linked.zip");
        File.CreateSymbolicLink(linked, Archive);
        Assert.Throws<UnauthorizedAccessException>(() => ProfileBackup.PreviewRestore(linked, Restored, "copy", Token));
        var preview = ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token);
        Directory.CreateDirectory(Restored);
        Directory.CreateSymbolicLink(Path.Combine(Restored, "profiles"), source.Home);
        Assert.Throws<UnauthorizedAccessException>(() => ProfileBackup.Restore(preview, Token));
        Assert.False(Directory.Exists(Path.Combine(source.Home, "copy")));
        Assert.Equal("unrelated", File.ReadAllText(outside));
    }

    [Fact]
    public void ACancelledOperationNeverCreatesAnArchiveOrDestination()
    {
        var cancelled = new CancellationToken(canceled: true);
        var preview = ProfileBackup.Preview(Source, Archive, Token);
        Assert.Throws<OperationCanceledException>(() => ProfileBackup.Create(preview, cancelled));
        Assert.False(File.Exists(Archive));
        ProfileBackup.Create(preview, Token);
        var restore = ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token);
        Assert.Throws<OperationCanceledException>(() => ProfileBackup.Restore(restore, cancelled));
        Assert.False(Directory.Exists(Restored));
    }

    [Fact]
    public void AnUnexpectedDatabaseTableOrTriggerIsNeverCarriedForward()
    {
        var profile = Source;
        using (var db = new SessionStore(profile.SessionsPath, profile.Name)) db.Create("Demo");
        Execute(profile.SessionsPath, "CREATE TRIGGER extra AFTER UPDATE ON sessions BEGIN SELECT 1; END;");
        Assert.Throws<InvalidDataException>(() => ProfileBackup.Preview(profile, Archive, Token));
        Assert.False(File.Exists(Archive));
    }

    [Fact]
    public void TheDatabaseSchemaIsCheckedAgainOnRestoreEvenAfterManifestReplacement()
    {
        var source = Source;
        using (var store = new SessionStore(source.SessionsPath, source.Name)) store.Create("Demo");
        SaveExample();
        string raw = Path.Combine(_root.FullName, "edited.db");
        using (var zip = ZipFile.OpenRead(Archive))
            zip.GetEntry("conversations.db")!.ExtractToFile(raw);
        Execute(raw, "CREATE TRIGGER foreign_trigger AFTER INSERT ON sessions BEGIN SELECT 1; END;");
        ReplacePayload("conversations.db", File.ReadAllBytes(raw));
        Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        Assert.False(Directory.Exists(Restored));
    }

    [Fact]
    public void CorruptOrOversizedCentralDirectoryIsRejectedBeforeLoadingEntries()
    {
        SaveExample();
        byte[] bytes = File.ReadAllBytes(Archive);
        File.WriteAllBytes(Archive, bytes[..^1]);
        Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        bytes.AsSpan(bytes.Length - 14, 4).Fill(0xff);
        File.WriteAllBytes(Archive, bytes);
        Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        Assert.False(Directory.Exists(Restored));
    }

    [Fact]
    public void AFileInTheDestinationDirectoryChainBlocksPreview()
    {
        SaveExample();
        File.WriteAllText(Restored, "Existing");
        Assert.Throws<IOException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        Assert.Equal("Existing", File.ReadAllText(Restored));
    }

    [Fact]
    public void ARecognizedProviderUsesOnlyItsStandardCredentialVariable()
    {
        var source = Source;
        var preset = ProviderPreset.All.Single(item => item.Name == "OpenAI");
        source.Save(new Preferences
        {
            Protocol = preset.Kind, BaseUrl = preset.BaseUrl, Model = "synthetic",
            KeyVariable = "SPECIAL_TEST_VARIABLE", Access = AccessMode.ReadOnly
        });
        SaveExample();
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        var settings = copy.Load();
        Assert.Equal("synthetic", settings.Model);
        Assert.Equal(preset.BaseUrl, settings.BaseUrl);
        Assert.Equal(preset.Kind, settings.Protocol);
        Assert.Equal(preset.KeyVariable, settings.KeyVariable);
        Assert.Equal(AccessMode.Chat, settings.Access);
        Assert.DoesNotContain("SPECIAL_TEST_VARIABLE", File.ReadAllText(copy.SettingsPath));
    }

    [Fact]
    public void RestoringAnArchiveWithAnUpdatedManifestStillDisablesUntrustedProviderAndAutomationSettings()
    {
        SaveExample();
        var replacement = JsonSerializer.SerializeToUtf8Bytes(new
        {
            access = "Ask", baseUrl = "https://not-a-provider.example.test/v1", keyVariable = "SYNTHETIC_KEY",
            gatewayExecutable = "untrusted", model = "example", autoReview = true, readProjectFiles = true,
            workspace = _root.FullName
        });
        ReplacePayload("settings.json", replacement);
        var plan = ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token);
        var profile = ProfileBackup.Restore(plan, Token);
        var settings = profile.Load();
        Assert.Equal(AccessMode.Chat, settings.Access);
        Assert.False(settings.ReadProjectFiles);
        Assert.False(settings.AutoReview);
        Assert.Null(settings.Workspace);
        Assert.Null(settings.GatewayExecutable);
        Assert.Equal("", settings.Model);
        Assert.Equal("", settings.KeyVariable);
        Assert.DoesNotContain("not-a-provider", settings.BaseUrl);
    }

    private void ReplacePayload(string path, byte[] payload)
    {
        using var zip = ZipFile.Open(Archive, ZipArchiveMode.Update);
        var manifest = zip.GetEntry("manifest.json")!;
        JsonNode node;
        using (var input = manifest.Open()) node = JsonNode.Parse(input)!;
        var member = node["files"]!.AsArray().Single(item => item!["path"]!.GetValue<string>() == path)!;
        member["length"] = payload.Length;
        member["sha256"] = Convert.ToHexString(SHA256.HashData(payload));
        manifest.Delete();
        zip.GetEntry(path)!.Delete();
        using (var file = zip.CreateEntry(path).Open()) file.Write(payload);
        using (var data = zip.CreateEntry("manifest.json").Open()) data.Write(Encoding.UTF8.GetBytes(node.ToJsonString()));
    }
}
