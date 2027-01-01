using System.Runtime.InteropServices;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class PlanFileRaceTests : ToolFixture
{
    private string Metadata => Path.Join(Workspace, ".hermes");
    private string Plans => Path.Join(Metadata, "plans");
    private const string Markdown = "# Approved text";
    private static readonly ApprovalHandler Unexpected = (_, _) =>
        throw new Xunit.Sdk.XunitException("A linked path must be rejected before the approval prompt.");

    [Theory]
    [InlineData("before")]
    [InlineData("approval")]
    [InlineData("staged")]
    public async Task CancellationCleansUpOnlyTheNewFilesAndDirectories(string when)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        if (when == "before") cancel.Cancel();
        var approved = false;
        var staged = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PlanFileWriter.WriteCheckedAsync(Workspace, Home, Markdown, (_, _) =>
            {
                approved = true;
                if (when == "approval") cancel.Cancel();
                return Task.FromResult(true);
            }, () =>
            {
                Assert.Single(Directory.GetFiles(Plans, ".hermes-tmp-*"));
                staged = true;
                cancel.Cancel();
            }, cancel.Token));
        Assert.Equal(when != "before", approved);
        Assert.Equal(when == "staged", staged);
        Assert.Empty(Directory.GetFileSystemEntries(Workspace));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupNeverRecursivelyDeletesAnOperatorsFile(bool existing)
    {
        if (existing) Directory.CreateDirectory(Plans);
        var handEdit = Path.Join(Plans, "notes.md");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PlanFileWriter.WriteCheckedAsync(Workspace, Home, Markdown, Allow, () =>
            {
                File.WriteAllText(handEdit, "keep");
                throw new InvalidOperationException("The selected conversation changed.");
            }, Token));
        Assert.Equal("keep", File.ReadAllText(handEdit));
        Assert.Equal(handEdit, Assert.Single(Directory.GetFiles(Plans)));
    }

    [Fact]
    public async Task ASecondApprovalCannotReuseAReservationForDirectoriesThatDidNotExist()
    {
        var path = "";
        await Assert.ThrowsAsync<IOException>(() =>
            PlanFileWriter.WriteAsync(Workspace, Home, "outer", async (_, token) =>
            {
                path = await PlanFileWriter.WriteAsync(Workspace, Home, "inner", Allow, token);
                return true;
            }, Token));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Plans)));
        Assert.Equal("inner", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("workspace")]
    [InlineData("metadata")]
    [InlineData("plans")]
    public async Task ExchangingAReviewedDirectoryRefusesEvenAnOrdinaryReplacement(string level)
    {
        string prior = Seed(".hermes/plans/notes.md", "old");
        string folder = level switch { "workspace" => Workspace, "metadata" => Metadata, _ => Plans };
        string retained = Path.Join(Root, "retained");
        await Assert.ThrowsAnyAsync<IOException>(() =>
            PlanFileWriter.WriteAsync(Workspace, Home, Markdown, (_, _) =>
            {
                Directory.Move(folder, retained);
                Seed(".hermes/plans/notes.md", "new");
                return Task.FromResult(true);
            }, Token));
        Assert.Equal("new", File.ReadAllText(prior));
        Assert.Single(Directory.GetFiles(Plans));
        Assert.Equal("old", File.ReadAllText(Assert.Single(Directory.GetFiles(retained, "*", SearchOption.AllDirectories))));
    }

    [Fact]
    public async Task SwappingAnAncestorAboveAnUnchangedProjectIsDetected()
    {
        if (OperatingSystem.IsWindows()) return;
        var ancestor = Directory.CreateDirectory(Path.Join(Root, "ancestor")).FullName;
        var project = Directory.CreateDirectory(Path.Join(ancestor, "project")).FullName;
        var saved = Path.Join(Root, "saved");
        await Assert.ThrowsAsync<IOException>(() =>
            PlanFileWriter.WriteAsync(project, Home, Markdown, (_, _) =>
            {
                Directory.Move(ancestor, saved);
                Directory.CreateDirectory(ancestor);
                Directory.Move(Path.Join(saved, "project"), project);
                return Task.FromResult(true);
            }, Token));
        Assert.Empty(Directory.GetFileSystemEntries(project));
    }

    [Fact]
    public async Task RecreatingAnEmptyFolderAtTheSamePathInvalidatesApproval()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Plans);
        await Assert.ThrowsAsync<IOException>(() =>
            PlanFileWriter.WriteAsync(Workspace, Home, Markdown, (_, _) =>
            {
                Directory.Delete(Plans);
                Directory.CreateDirectory(Plans);
                return Task.FromResult(true);
            }, Token));
        Assert.Empty(Directory.GetFileSystemEntries(Plans));
    }

    [Theory]
    [InlineData("metadata")]
    [InlineData("plans")]
    [InlineData("missing")]
    [InlineData("workspace")]
    [InlineData("parent")]
    public async Task ExistingLinksAreRejectedBeforeTheReview(string level)
    {
        if (OperatingSystem.IsWindows()) return;
        string folder = level switch
        {
            "workspace" or "parent" => Path.Join(Root, "alias"),
            "metadata" => Metadata,
            _ => Plans
        };
        Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        string outside = Path.Join(Root, "outside");
        if (level != "missing") Directory.CreateDirectory(outside);
        if (level == "parent") Directory.CreateDirectory(Path.Join(outside, "child"));
        Directory.CreateSymbolicLink(folder, outside);
        string project = level switch { "workspace" => folder, "parent" => Path.Join(folder, "child"), _ => Workspace };
        await Assert.ThrowsAnyAsync<IOException>(() =>
            PlanFileWriter.WriteAsync(project, Home, Markdown, Unexpected, Token));
        if (Directory.Exists(outside))
            Assert.Empty(Directory.GetFiles(outside, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ALinkInstalledDuringApprovalCannotRedirectAPlan()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Plans);
        string outside = Directory.CreateDirectory(Path.Join(Root, "outside")).FullName;
        await Assert.ThrowsAnyAsync<IOException>(() =>
            PlanFileWriter.WriteAsync(Workspace, Home, Markdown, (_, _) =>
            {
                Directory.Delete(Plans);
                Directory.CreateSymbolicLink(Plans, outside);
                return Task.FromResult(true);
            }, Token));
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Theory]
    [InlineData("file")]
    [InlineData("directory")]
    [InlineData("link")]
    [InlineData("dangling")]
    [InlineData("hardlink")]
    [InlineData("fifo")]
    public async Task ANameClaimedDuringReviewIsNeverOpenedOrReplaced(string entry)
    {
        if (OperatingSystem.IsWindows() && entry is not ("file" or "directory")) return;
        Directory.CreateDirectory(Plans);
        string original = Seed("keep.md", "untouched");
        await Assert.ThrowsAnyAsync<IOException>(() =>
            PlanFileWriter.WriteAsync(Workspace, Home, Markdown, (request, _) =>
            {
                string name = request.Description["Save plan as ".Length..];
                switch (entry)
                {
                    case "file": File.WriteAllText(name, "existing"); break;
                    case "directory": Directory.CreateDirectory(name); break;
                    case "link": File.CreateSymbolicLink(name, original); break;
                    case "dangling": File.CreateSymbolicLink(name, original + ".missing"); break;
                    case "hardlink": Assert.Equal(0, MakeLink(original, name)); break;
                    case "fifo": Assert.Equal(0, MakePipe(name, 0x180)); break;
                }
                return Task.FromResult(true);
            }, Token));
        Assert.Equal("untouched", File.ReadAllText(original));
        var existing = Assert.Single(Directory.GetFileSystemEntries(Plans));
        if (entry == "file") Assert.Equal("existing", File.ReadAllText(existing));
    }

    [Fact]
    public async Task AFileCreatedAfterStagingAlsoWinsWithoutBeingOverwritten()
    {
        string? target = null;
        await Assert.ThrowsAnyAsync<IOException>(() =>
            PlanFileWriter.WriteCheckedAsync(Workspace, Home, Markdown, (request, _) =>
            {
                target = request.Description["Save plan as ".Length..];
                return Task.FromResult(true);
            }, () => File.WriteAllText(target!, "other"), Token));
        Assert.Equal(target, Assert.Single(Directory.GetFiles(Plans)));
        Assert.Equal("other", File.ReadAllText(target!));
    }

    [Fact]
    public async Task AReplacementUnderTheTemporaryNameIsNeitherPublishedNorRemoved()
    {
        string moved = Path.Join(Root, "original");
        await Assert.ThrowsAnyAsync<IOException>(() =>
            PlanFileWriter.WriteCheckedAsync(Workspace, Home, Markdown, Allow, () =>
            {
                string temp = Assert.Single(Directory.GetFiles(Plans));
                File.Move(temp, moved);
                File.WriteAllText(temp, "replacement");
            }, Token));
        Assert.Equal(Markdown, File.ReadAllText(moved));
        Assert.Equal("replacement", File.ReadAllText(Assert.Single(Directory.GetFiles(Plans))));
        Assert.Empty(Directory.GetFiles(Plans, "*.md"));
    }

    [Fact]
    public async Task ChangedStagedBytesOnTheSameInodeCannotBePublished()
    {
        if (OperatingSystem.IsWindows()) return;
        await Assert.ThrowsAnyAsync<IOException>(() =>
            PlanFileWriter.WriteCheckedAsync(Workspace, Home, Markdown, Allow, () =>
            {
                string staged = Assert.Single(Directory.GetFiles(Plans));
                var earlier = File.GetLastWriteTimeUtc(staged);
                File.WriteAllText(staged, new string('x', Markdown.Length));
                File.SetLastWriteTimeUtc(staged, earlier);
            }, Token));
        Assert.False(Directory.Exists(Metadata));
    }

    [Fact]
    public async Task LinuxStagingIsAnchoredToTheReviewedDirectoryAcrossARename()
    {
        if (!OperatingSystem.IsLinux()) return;
        string moved = Path.Join(Root, "moved");
        await Assert.ThrowsAnyAsync<IOException>(() =>
            PlanFileWriter.WriteCheckedAsync(Workspace, Home, Markdown, Allow, () =>
            {
                Directory.Move(Plans, moved);
                string tempName = Path.GetFileName(Assert.Single(Directory.GetFiles(moved)));
                Directory.CreateDirectory(Plans);
                File.WriteAllText(Path.Join(Plans, tempName), "replacement");
            }, Token));
        Assert.Empty(Directory.GetFileSystemEntries(moved));
        Assert.Equal("replacement", File.ReadAllText(Assert.Single(Directory.GetFiles(Plans))));
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int MakeLink(string source, string destination);

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakePipe(string path, uint mode);
}
