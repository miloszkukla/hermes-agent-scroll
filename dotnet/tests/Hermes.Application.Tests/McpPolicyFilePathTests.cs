using System.Runtime.InteropServices;

namespace Hermes.Application.Tests;

public sealed partial class McpPolicyFileTests
{
    [Theory]
    [InlineData("mcp.json", "directory")]
    [InlineData("mcp.json", "link")]
    [InlineData("mcp.json", "broken")]
    [InlineData("mcp.json", "duplicate")]
    [InlineData("mcp.json", "pipe")]
    [InlineData("settings.json", "directory")]
    [InlineData("settings.json", "link")]
    [InlineData("settings.json", "broken")]
    [InlineData("settings.json", "duplicate")]
    [InlineData("settings.json", "pipe")]
    [InlineData("settings.lock", "directory")]
    [InlineData("settings.lock", "link")]
    [InlineData("settings.lock", "broken")]
    [InlineData("settings.lock", "duplicate")]
    [InlineData("settings.lock", "pipe")]
    public async Task PrivateFilesRejectSubstitutesWithoutBlocking(string name, string kind)
    {
        if (OperatingSystem.IsWindows() && kind != "directory") return;
        var path = Path.Join(_profile.Home, name);
        var other = Path.Join(_root.FullName, "other");
        File.WriteAllText(other, "{}");
        switch (kind)
        {
            case "directory": Directory.CreateDirectory(path); break;
            case "link": File.CreateSymbolicLink(path, other); break;
            case "broken": File.CreateSymbolicLink(path, other + ".missing"); break;
            case "duplicate": Assert.Equal(0, Link(other, path)); break;
            case "pipe": Assert.Equal(0, MkFifo(path, 0x180)); break;
        }
        await Task.Run(() =>
        {
            if (name == "settings.lock")
            {
                using var file = Review();
                Assert.Throws<IOException>(() => file.Save(Updated, () => { }, Token));
                Assert.Equal(Original, File.ReadAllText(Policy));
            }
            else Assert.Throws<IOException>(() => McpPolicyFile.Open(_profile, Token));
        }, Token).WaitAsync(TimeSpan.FromSeconds(4), Token);
        Assert.Equal("{}", File.ReadAllText(other));
        Assert.False(File.Exists(other + ".missing"));
        Assert.Empty(Stages);
    }

    [Fact]
    public void LinkedParentIsRejectedEvenWhenTheProfileItselfIsAnOrdinaryDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        string original = Path.Join(_root.FullName, "original");
        string alias = Path.Join(_root.FullName, "alias");
        var profile = new Profile(original);
        File.WriteAllText(Path.Join(profile.Home, "mcp.json"), Original);
        Directory.CreateSymbolicLink(alias, original);
        var other = new Profile(alias);
        Assert.Throws<IOException>(() => McpPolicyFile.Open(other, Token));
        Assert.False(File.Exists(Path.Join(profile.Home, "settings.lock")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RenamingAnAncestorCannotRedirectTheWriteOrCleanup(bool link)
    {
        if (OperatingSystem.IsWindows()) return; // Windows directory leases prevent renaming.
        using var file = Review();
        string parent = Path.GetDirectoryName(_profile.Home)!;
        string moved = parent + ".old";
        string destination = parent + ".new";
        string substitute = Path.Join(destination, _profile.Name);
        Directory.CreateDirectory(substitute);
        File.WriteAllText(Path.Join(substitute, "mcp.json"), "{}");
        Assert.Throws<IOException>(() => file.Save(Updated, () =>
        {
            Directory.Move(parent, moved);
            if (link) Directory.CreateSymbolicLink(parent, destination);
            else Directory.Move(destination, parent);
        }, Token));
        Assert.Equal("{}", File.ReadAllText(Policy));
        Assert.False(File.Exists(Writer));
        string previous = Path.Join(moved, _profile.Name);
        Assert.Equal(Original, File.ReadAllText(Path.Join(previous, "mcp.json")));
        Assert.Empty(Directory.GetFiles(previous, "*.tmp"));
        Assert.Empty(Stages);
    }

    [Fact]
    public void ReplacingTheLockDuringApprovalRefusesPublication()
    {
        if (OperatingSystem.IsWindows()) return;
        using var file = Review();
        Assert.Throws<IOException>(() => file.Save(Updated, () => Profile.WriteAtomic(Writer, "other"), Token));
        Assert.Equal("other", File.ReadAllText(Writer));
        Assert.Equal(Original, File.ReadAllText(Policy));
        Assert.Empty(Stages);
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link(string existing, string link);

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MkFifo(string path, int mode);
}
