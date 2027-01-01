using Hermes.Gateway;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public void GatewayBookmarksAreExplicitAndProfileLocalAndRejectStaleRemoval()
    {
        var book = new GatewayBookmarks(_profile);
        Assert.Empty(book.List());
        Assert.False(File.Exists(book.FilePath));
        var remote = new GatewayBookmark("Work", "https://gateway.example/team", RemoteGatewayAuthentication.SessionToken);
        var ssh = new GatewayBookmark("Laptop", "alex@lab-host", RemoteHermes: "/opt/hermes/bin/hermes", GatewayProfile: "work", Port: 2222);
        book.Add(remote);
        book.Add(ssh);
        Assert.Equal([ssh, remote], new GatewayBookmarks(_profile).List());
        Assert.Empty(new GatewayBookmarks(new Profile(_root.FullName, "other")).List());
        Assert.Throws<InvalidOperationException>(() => book.Add(ssh with { Name = "work" }));
        Assert.Throws<InvalidOperationException>(() => book.Remove(ssh with { Port = 2200 }));
        Assert.Equal(2, book.List().Count);
        book.Remove(ssh);
        Assert.Equal(remote, Assert.Single(book.List()));
        string wire = File.ReadAllText(book.FilePath);
        Assert.DoesNotContain("start", wire);
        Assert.DoesNotContain("password", wire);
        Assert.DoesNotContain("secret", wire);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(book.FilePath));
    }

    [Theory]
    [InlineData("https://gateway.example/path?token=value")]
    [InlineData("https://user:password@gateway.example")]
    [InlineData("https://gateway.example/path#secret")]
    [InlineData("http://gateway.example")]
    [InlineData("https://gateway.example/path/../other")]
    public void GatewayBookmarksRejectUnsafeUrlsAndMixedConnectionTypes(string url)
    {
        var book = new GatewayBookmarks(_profile);
        var row = new GatewayBookmark("Team", url, RemoteGatewayAuthentication.Bearer);
        Assert.ThrowsAny<ArgumentException>(() => book.Add(row));
        Assert.ThrowsAny<ArgumentException>(() => book.Add(row with { Address = "host", RemoteHermes = "hermes" }));
        Assert.ThrowsAny<ArgumentException>(() => book.Add(new("SSH", "host", RemoteHermes: "hermes --version")));
        Assert.False(File.Exists(book.FilePath));
    }

    [Fact]
    public void UnknownCredentialFieldsAndSymlinksAreNeverLoadedOrRewritten()
    {
        var book = new GatewayBookmarks(_profile);
        const string unsafeFile = """[{"name":"Lab","address":"https://lab.example","authentication":"Bearer","token":"fake-private"}]""";
        File.WriteAllText(book.FilePath, unsafeFile);
        var invalid = Assert.Throws<InvalidDataException>(() => book.List());
        Assert.DoesNotContain("fake-private", invalid.ToString());
        var row = new GatewayBookmark("Other", "lab", RemoteHermes: "hermes");
        Assert.Throws<InvalidDataException>(() => book.Add(row));
        Assert.Equal(unsafeFile, File.ReadAllText(book.FilePath));
        if (OperatingSystem.IsWindows()) return;
        File.Delete(book.FilePath);
        var elsewhere = Path.Combine(_root.FullName, "not-ours.json");
        File.WriteAllText(elsewhere, "[]");
        File.CreateSymbolicLink(book.FilePath, elsewhere);
        Assert.Throws<InvalidDataException>(() => book.List());
        Assert.Throws<InvalidDataException>(() => book.Add(row));
        Assert.Equal("[]", File.ReadAllText(elsewhere));
    }
}
