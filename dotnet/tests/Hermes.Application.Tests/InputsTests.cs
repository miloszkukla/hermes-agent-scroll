using System.IO.Compression;
using System.Text;
using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed class InputsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("-option")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("nested/path")]
    [InlineData(@"nested\path")]
    [InlineData(" default ")]
    [InlineData("COM1")]
    [InlineData("nul")]
    [InlineData("tab\n")]
    [InlineData("")]
    public void ProfileRejectsPathsAndDeviceNames(string name) => Assert.False(Profile.ValidName(name));

    [Theory]
    [InlineData("http://server.tld/v1")]
    [InlineData("https://example.org/v1?token=abc")]
    [InlineData("https://user:pass@example.org")]
    [InlineData("https://example.org/v1#other")]
    [InlineData("file:///var/lib/app")]
    public void RejectsUnusableProviderEndpoints(string address) =>
        Assert.Throws<ArgumentException>(() => new Preferences { BaseUrl = address }.Validate());

    [Fact]
    public void TitleNeverSplitsSurrogatePairs()
    {
        Assert.Equal("New chat", AgentHost.TitleFrom("  \n  "));
        Assert.Equal("one two", AgentHost.TitleFrom("\tone \n two "));
        var value = new string('x', 78);
        Assert.Equal(value + "…", AgentHost.TitleFrom(value + "🌐xyz"));
    }

    [Fact]
    public void ProfileStorageAndSettingsAreIndependent()
    {
        var root = Directory.CreateTempSubdirectory("HermesProfiles-");
        try
        {
            var a = new Profile(root.FullName, "one");
            var b = new Profile(root.FullName, "two");
            var settings = new Preferences { Theme = Appearance.Light, Workspace = root.FullName, Model = "local" };
            a.Save(settings);
            Assert.Equal(settings, a.Load());
            Assert.NotEqual(settings, b.Load());
            Assert.Equal(["one", "two"], a.Names());
            Assert.Throws<ArgumentException>(() => a.Save(settings with { OutputTokens = settings.ContextWindow }));
            Assert.Equal(settings, a.Load());
            Assert.Empty(Directory.GetFiles(a.Home, "*.tmp"));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(a.SettingsPath));
                var alias = Path.Combine(root.FullName, "profiles", "alias");
                Directory.CreateSymbolicLink(alias, b.Home);
                Assert.DoesNotContain("alias", a.Names());
                Assert.Throws<IOException>(() => new Profile(root.FullName, "alias"));
            }
            using var first = new AgentHost(a);
            using var second = new AgentHost(b);
            var chat = first.CreateChat("Private conversation");
            Assert.Null(second.Store.Get(chat.Id));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task WordAttachmentSendsOnlyExtractedContent()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("word/document.xml").Open()))
                writer.Write("""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>Decision log</w:t></w:r></w:p></w:body></w:document>""");
            using (var writer = new StreamWriter(zip.CreateEntry("word/_rels/other.xml").Open()))
                writer.Write("ignore this external reference");
        }
        buffer.Position = 0;
        var item = await Attachments.ReadAsync("agenda.docx", buffer, Token);
        Assert.Equal("text/plain", item.MediaType);
        var text = Encoding.UTF8.GetString(Convert.FromBase64String(item.DataBase64));
        Assert.Contains("Decision log", text);
        Assert.DoesNotContain("external", text);
    }

    [Fact]
    public async Task AttachmentLimitsApplyBeforePersistence()
    {
        var tooLong = new byte[Attachments.MaxTextBytes + 1];
        Array.Fill(tooLong, (byte)'x');
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Attachments.ReadAsync("long.md", new MemoryStream(tooLong), Token));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Attachments.ReadAsync("binary.md", new MemoryStream([0, 1, 2]), Token));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Attachments.ReadAsync("broken.pdf", new MemoryStream("%PDF-invalid"u8.ToArray()), Token));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Attachments.ReadAsync("invalid-encoding.md", new MemoryStream([0xff, 0x7f]), Token));
        var png = new byte[Attachments.MaxFileBytes + 1];
        new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(png, 0);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Attachments.ReadAsync("large.png", new MemoryStream(png), Token));
    }
}
