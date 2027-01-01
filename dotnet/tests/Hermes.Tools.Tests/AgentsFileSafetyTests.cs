using System.Runtime.InteropServices;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class AgentsFileSafetyTests : ToolFixture
{
    private string Target => Path.Join(Workspace, "AGENTS.md");
    private const string Original = "# Human policy\r\nUse local tools only.\n";
    private const string Body = "Run dotnet test.";
    private static readonly ApprovalHandler Unexpected = (_, _) =>
        throw new Xunit.Sdk.XunitException("A stale or unsafe snapshot must never request approval.");

    [Theory]
    [InlineData("profiles/default")]
    [InlineData("profiles/default/project")]
    [InlineData("profiles/other")]
    [InlineData("workspace/.hermes")]
    [InlineData("workspace/.git")]
    [InlineData("workspace/.ssh")]
    public void InstructionsCannotBeWrittenInProfilesOrProtectedDirectories(string path)
    {
        string project = Directory.CreateDirectory(Path.Combine(Root, path)).FullName;
        Assert.Throws<UnauthorizedAccessException>(() => AgentsFile.Capture(project, Home, Token));
        Assert.Empty(Directory.GetFileSystemEntries(project));
    }

    [Fact]
    public void NoFallbackToAmbientOrMissingDirectory()
    {
        foreach (var path in new[] { ".", Path.Join(Workspace, "..", "workspace"), Workspace + "\nunsafe", Workspace + "\u202e" })
            Assert.Throws<UnauthorizedAccessException>(() => AgentsFile.Capture(path, Home, Token));
        Assert.Throws<IOException>(() => AgentsFile.Capture(Path.Join(Root, "missing"), Home, Token));
        Assert.False(File.Exists(Target));
    }

    [Theory]
    [InlineData("file")]
    [InlineData("missing")]
    [InlineData("root")]
    [InlineData("ancestor")]
    public void LinkedFilesAndAncestorsAreRefusedBeforeReading(string kind)
    {
        if (OperatingSystem.IsWindows()) return;
        var outside = Directory.CreateDirectory(Path.Join(Root, "outside")).FullName;
        string original = Path.Join(outside, "private");
        File.WriteAllText(original, "never read this");
        if (kind is "file" or "missing")
        {
            File.CreateSymbolicLink(Target, kind == "file" ? original : original + ".missing");
            var error = Assert.Throws<UnauthorizedAccessException>(() => AgentsFile.Capture(Workspace, Home, Token));
            Assert.DoesNotContain("never read this", error.Message);
        }
        else
        {
            string alias = Path.Join(Root, "alias");
            Directory.CreateSymbolicLink(alias, outside);
            Directory.CreateDirectory(Path.Join(outside, "child"));
            string project = kind == "root" ? alias : Path.Join(alias, "child");
            Assert.Throws<IOException>(() => AgentsFile.Capture(project, Home, Token));
        }
    }

    [Theory]
    [InlineData("hardlink")]
    [InlineData("fifo")]
    [InlineData("directory")]
    [InlineData("executable")]
    [InlineData("readonly")]
    public void SpecialOrNonWritableFilesAreNotReplaced(string entry)
    {
        if (OperatingSystem.IsWindows() && entry != "directory") return;
        switch (entry)
        {
            case "hardlink": Assert.Equal(0, MakeLink(Seed("private", "untouched"), Target)); break;
            case "fifo": Assert.Equal(0, MakePipe(Target, 0x180)); break;
            case "directory": Directory.CreateDirectory(Target); break;
            default:
                if (OperatingSystem.IsWindows()) return;
                Seed("AGENTS.md", Original);
                File.SetUnixFileMode(Target, (UnixFileMode)(entry == "executable" ? 0x1C0 : 0x100));
                Assert.Throws<UnauthorizedAccessException>(() => AgentsFile.Capture(Workspace, Home, Token));
                return;
        }
        Assert.Throws<IOException>(() => AgentsFile.Capture(Workspace, Home, Token));
    }

    [Fact]
    public async Task OriginalBytesAreCheckedEvenWhenTheTimestampAndLengthMatch()
    {
        Seed("AGENTS.md", Original);
        DateTime time = File.GetLastWriteTimeUtc(Target);
        using var file = AgentsFile.Capture(Workspace, Home, Token);
        var preview = file.Preview(Body);
        string changed = new('x', Original.Length);
        File.WriteAllText(Target, changed);
        File.SetLastWriteTimeUtc(Target, time);
        Assert.Throws<IOException>(file.Verify);
        await Assert.ThrowsAsync<IOException>(() => file.WriteAsync(preview, Unexpected, token: Token));
        Assert.Equal(changed, File.ReadAllText(Target));
    }

    [Theory]
    [InlineData("create")]
    [InlineData("delete")]
    [InlineData("replace")]
    [InlineData("edit")]
    [InlineData("chmod")]
    [InlineData("hardlink")]
    [InlineData("redirect")]
    public async Task TheReviewedStateMustSurviveApproval(string change)
    {
        if (OperatingSystem.IsWindows() && change is "chmod" or "hardlink" or "redirect") return;
        if (change != "create") Seed("AGENTS.md", Original);
        string other = Path.Join(Root, "other");
        File.WriteAllText(other, "untouched");
        using var file = AgentsFile.Capture(Workspace, Home, Token);
        var preview = file.Preview(Body);
        await Assert.ThrowsAnyAsync<IOException>(() => file.WriteAsync(preview, (_, _) =>
        {
            switch (change)
            {
                case "create":
                case "edit":
                    File.WriteAllText(Target, "operator edit");
                    break;
                case "delete": File.Delete(Target); break;
                case "replace":
                    DateTime prior = File.GetLastWriteTimeUtc(Target);
                    File.Move(Target, Path.Join(Root, "held"));
                    File.WriteAllText(Target, Original);
                    File.SetLastWriteTimeUtc(Target, prior);
                    break;
                case "chmod":
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Target, (UnixFileMode)0x1B0);
                    break;
                case "hardlink": Assert.Equal(0, MakeLink(Target, Path.Join(Root, "copy"))); break;
                case "redirect":
                    File.Delete(Target);
                    File.CreateSymbolicLink(Target, other);
                    break;
            }
            return Task.FromResult(true);
        }, token: Token));
        Assert.Equal("untouched", File.ReadAllText(other));
        if (change is "create" or "edit") Assert.Equal("operator edit", File.ReadAllText(Target));
        else if (change == "delete") Assert.False(File.Exists(Target));
        else if (change != "redirect") Assert.Equal(Original, File.ReadAllText(Target));
        Assert.Empty(Directory.GetFiles(Workspace, ".hermes-tmp-*"));
    }

    [Fact]
    public async Task AnotherApprovedSnapshotOfTheSameFileCannotOverwriteACommittedEdit()
    {
        Seed("AGENTS.md", Original);
        using var first = AgentsFile.Capture(Workspace, Home, Token);
        using var other = AgentsFile.Capture(Workspace, Home, Token);
        var accepted = other.Preview("Second review");
        await Assert.ThrowsAsync<IOException>(() => first.WriteAsync(first.Preview(Body), async (_, token) =>
        {
            await other.WriteAsync(accepted, Allow, token: token);
            return true;
        }, token: Token));
        Assert.Equal(accepted.Markdown, File.ReadAllText(Target));
        Assert.Equal(Target, Assert.Single(Directory.GetFiles(Workspace)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwappedWorkspaceCannotRedirectAReviewedWrite(bool prior)
    {
        if (OperatingSystem.IsWindows()) return;
        if (prior) Seed("AGENTS.md", Original);
        using var file = AgentsFile.Capture(Workspace, Home, Token);
        string held = Path.Join(Root, "held");
        await Assert.ThrowsAsync<IOException>(() => file.WriteAsync(file.Preview(Body), (_, _) =>
        {
            Directory.Move(Workspace, held);
            Directory.CreateDirectory(Workspace);
            File.WriteAllText(Target, "different project");
            return Task.FromResult(true);
        }, token: Token));
        Assert.Equal("different project", File.ReadAllText(Target));
        if (prior) Assert.Equal(Original, File.ReadAllText(Path.Join(held, "AGENTS.md")));
        else Assert.Empty(Directory.GetFiles(held));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHandEditAfterStagingWins(bool prior)
    {
        if (prior) Seed("AGENTS.md", Original);
        using var file = AgentsFile.Capture(Workspace, Home, Token);
        await Assert.ThrowsAsync<IOException>(() => file.WriteAsync(file.Preview(Body), Allow, () =>
        {
            if (Directory.GetFiles(Workspace, ".hermes-tmp-*").Length != 0)
                File.WriteAllText(Target, "appeared after the review");
        }, Token));
        Assert.Equal("appeared after the review", File.ReadAllText(Target));
        Assert.Equal(Target, Assert.Single(Directory.GetFiles(Workspace)));
    }

    [Theory]
    [InlineData(false, "approval")]
    [InlineData(false, "stage")]
    [InlineData(false, "published")]
    [InlineData(true, "approval")]
    [InlineData(true, "stage")]
    [InlineData(true, "published")]
    public async Task CancellationRestoresExactPriorBytesAndFileIdentity(bool exists, string moment)
    {
        if (exists) Seed("AGENTS.md", Original);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var file = AgentsFile.Capture(Workspace, Home, Token);
        var preview = file.Preview(Body);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => file.WriteCheckedAsync(preview, (_, _) =>
        {
            if (moment == "approval") cancellation.Cancel();
            return Task.FromResult(true);
        }, () =>
        {
            if (moment == "stage" && Directory.GetFiles(Workspace, ".hermes-tmp-*").Length != 0)
                cancellation.Cancel();
        }, () =>
        {
            Assert.Equal(preview.Markdown, File.ReadAllText(Target));
            if (moment == "published") cancellation.Cancel();
        }, cancellation.Token));
        file.Verify();
        if (exists) Assert.Equal(Original, File.ReadAllText(Target));
        else Assert.False(File.Exists(Target));
        Assert.Empty(Directory.GetFiles(Workspace, ".hermes-tmp-*"));
    }

    [Fact]
    public async Task ANewLowercaseFileIsRespectedEvenIfItAppearsAfterPublication()
    {
        using var file = AgentsFile.Capture(Workspace, Home, Token);
        var preview = file.Preview(Body);
        string alias = Path.Join(Workspace, "agents.md");
        bool independentName = false;
        try
        {
            await file.WriteCheckedAsync(preview, Allow, null, () =>
            {
                if (File.Exists(alias)) return;
                independentName = true;
                File.WriteAllText(alias, "human text");
            }, Token);
        }
        catch (IOException) when (independentName)
        {
            Assert.False(File.Exists(Target));
            Assert.Equal("human text", File.ReadAllText(alias));
            return;
        }
        Assert.False(independentName);
        Assert.Equal(preview.Markdown, File.ReadAllText(alias));
    }

    [Fact]
    public async Task ReplacingAStagedFileCannotPublishOrDeleteTheReplacement()
    {
        Seed("AGENTS.md", Original);
        using var file = AgentsFile.Capture(Workspace, Home, Token);
        string moved = Path.Join(Root, "moved");
        await Assert.ThrowsAnyAsync<IOException>(() => file.WriteAsync(file.Preview(Body), Allow, () =>
        {
            var staged = Directory.GetFiles(Workspace, ".hermes-tmp-*").SingleOrDefault();
            if (staged == null) return;
            File.Move(staged, moved);
            File.WriteAllText(staged, "third party");
        }, Token));
        file.Verify();
        Assert.Equal("third party", File.ReadAllText(Assert.Single(Directory.GetFiles(Workspace, ".hermes-tmp-*"))));
        Assert.Equal(Original, File.ReadAllText(Target));
    }

    [Fact]
    public async Task SessionGuardCanCancelBeforeApprovalWithoutLeavingAnyStage()
    {
        using var file = AgentsFile.Capture(Workspace, Home, Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            file.WriteAsync(file.Preview(Body), Unexpected, cancel.Cancel, cancel.Token));
        Assert.Empty(Directory.GetFileSystemEntries(Workspace));
    }

    [Fact]
    public async Task FailureAfterExchangeLeavesAnOperatorsNewEditAndTheRecoveryFile()
    {
        Seed("AGENTS.md", Original);
        using var file = AgentsFile.Capture(Workspace, Home, Token);
        var preview = file.Preview(Body);
        var error = await Assert.ThrowsAsync<IOException>(() => file.WriteCheckedAsync(preview, Allow, null, () =>
        {
            Assert.Equal(preview.Markdown, File.ReadAllText(Target));
            File.WriteAllText(Target, "do not remove this edit");
            throw new InvalidOperationException("The view closed.");
        }, Token));
        string recovery = Assert.Single(Directory.GetFiles(Workspace, ".hermes-tmp-*"));
        Assert.Contains(Path.GetFileName(recovery), error.Message);
        Assert.Equal(Original, File.ReadAllText(recovery));
        Assert.Equal("do not remove this edit", File.ReadAllText(Target));
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int MakeLink(string source, string destination);

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakePipe(string path, uint mode);
}
