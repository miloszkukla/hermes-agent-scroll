using System.Runtime.InteropServices;

namespace Hermes.Tools.Tests;

public sealed class FileAccessIdentityTests : ToolFixture
{
    [Theory]
    [InlineData(Architecture.Arm64, 0x8000)]
    [InlineData(Architecture.X64, 0x20000)]
    public void LinuxNoFollowUsesTheTargetAbi(Architecture architecture, int flag)
    {
        Assert.Equal(flag, FileAccessPolicy.LinuxNoFollow(architecture));
    }

    internal static void Link(string path, string alias)
    {
        if (OperatingSystem.IsWindows()) Assert.True(CreateHardLink(alias, path, IntPtr.Zero));
        else Assert.Equal(0, MakeHardLink(path, alias));
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int MakeHardLink(string previous, string current);

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLink(string alias, string original, IntPtr reserved);

    [Fact]
    public async Task HardLinkedPlainTextIsUnavailableUntilTheAliasIsRemoved()
    {
        var path = Seed("ordinary.md", "confidential draft");
        var alias = Path.Join(Root, "alias.md");
        Assert.True(FileAccessPolicy.IsRegular(path));
        Link(path, alias);
        Assert.False(FileAccessPolicy.IsRegular(path));
        Assert.False(FileAccessPolicy.IsRegular(alias));
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var read = await Call(tools, "read_file", new { path });
        Assert.True(read.IsError);
        Assert.DoesNotContain("confidential draft", read.Content);
        var search = await Run(tools, "search_files", new { pattern = "confidential" });
        Assert.DoesNotContain("confidential draft", search.GetRawText());
        Assert.True((await Call(tools, "patch", new { path, old_string = "draft", new_string = "copy" })).IsError);
        Assert.Equal("confidential draft", File.ReadAllText(alias));
        Assert.Empty(tools.Checkpoints);
        File.Delete(alias);
        Assert.True(FileAccessPolicy.IsRegular(path));
        await Run(tools, "read_file", new { path });
        await Run(tools, "write_file", new { path, content = "edited" });
        Assert.Equal("edited", File.ReadAllText(path));
    }

    [Fact]
    public void MetadataProbeWorksWithExclusiveHandlesAndRejectsDirectoriesAndMissingPaths()
    {
        var path = Seed("café λ.md", "test");
        using var locked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(FileAccessPolicy.IsRegular(path));
        Assert.False(FileAccessPolicy.IsRegular(Workspace));
        Assert.False(FileAccessPolicy.IsRegular(Path.Join(Workspace, "missing.md")));
    }

    [Fact]
    public async Task WindowsLongPathsAndExtendedLengthFileNamesUseTheSameLinkCheck()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Seed(Path.Join(new string('a', 100), new string('b', 100), new string('c', 100), "test.md"), "plain");
        Assert.True(path.Length > 260);
        Assert.True(FileAccessPolicy.IsRegular(path));
        await using var tools = new WorkspaceTools(Home, Workspace);
        var page = await Run(tools, "read_file", new { path });
        Assert.Contains("plain", page.GetProperty("content").GetString());
        var extended = path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        Assert.True(FileAccessPolicy.IsRegular(extended));
        Link(extended, Path.Join(Workspace, "alias.md"));
        Assert.False(FileAccessPolicy.IsRegular(path));
        Assert.False(FileAccessPolicy.IsRegular(extended));
    }
}
