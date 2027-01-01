using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class LibraryIdentityTests : ToolFixture
{
    private sealed class Inbox : ILibraryInbox
    {
        public LibraryPlan? Plan { get; private set; }
        public bool Enabled(string area) => true;

        public ToolResult Stage(LibraryPlan plan, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Plan = plan;
            return ToolJson.Result(new { staged = true });
        }
    }

    private static readonly ApprovalHandler Unexpected = (_, _) =>
        throw new Xunit.Sdk.XunitException("A staged change cannot use an inline approval.");

    private string Full(string path) => Path.GetFullPath(path, Home);

    private async Task<LibraryPlan> Stage(string area, string name = "first", string? category = null)
    {
        var inbox = new Inbox();
        ToolResult result;
        if (area == "memory")
        {
            var args = JsonSerializer.SerializeToElement(new { action = "add", target = "memory", content = "use metric" });
            result = await new MemoryStore(Home).ExecuteAsync(args, Unexpected, Token, inbox);
        }
        else
        {
            var content = SkillCatalog.Template(name, "A local guide.", "Check the output.");
            var args = JsonSerializer.SerializeToElement(new { action = "create", name, category, content });
            result = await new SkillCatalog(Home).ManageAsync(args, Unexpected, Token, inbox: inbox);
        }
        Assert.False(result.IsError, result.Content);
        var plan = Assert.IsType<LibraryPlan>(inbox.Plan);
        Assert.NotNull(plan.MissingParents);
        Assert.Single(plan.MissingParents);
        return JsonSerializer.Deserialize<LibraryPlan>(JsonSerializer.SerializeToUtf8Bytes(plan))!;
    }

    private Task Apply(LibraryPlan plan) => plan.Area == "memory"
        ? new MemoryStore(Home).ApplyPlanAsync(plan, Token)
        : new SkillCatalog(Home).ApplyPlanAsync(plan, Token);

    private async Task Conflict(LibraryPlan plan)
    {
        await Assert.ThrowsAsync<LibraryConflictException>(() => Apply(plan));
        foreach (var file in plan.Files.Where(f => f.Before == null))
            Assert.False(File.Exists(Full(file.Path)));
    }

    [Theory]
    [InlineData("memory", "memories", null, 0)]
    [InlineData("skills", "skills", null, 1)]
    [InlineData("skills", "skills", "work", 2)]
    [InlineData("skills", "skills/work", "work", 1)]
    public async Task ReplacedEmptyAncestorInvalidatesAnAbsentFirstFile(string area, string path, string? category, int count)
    {
        var folder = Directory.CreateDirectory(Full(path)).FullName;
        var plan = await Stage(area, category: category);
        Assert.Equal(count, plan.MissingParents![0]);
        Directory.Move(folder, Path.Join(Root, "prior"));
        Directory.CreateDirectory(folder);
        await Conflict(plan);
        await Conflict(plan with { MissingParents = [count + 1] });
        Assert.Empty(Directory.GetFileSystemEntries(folder));
        Assert.False(Directory.Exists(Full("leases")));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("skills")]
    public async Task RemovingAndRecreatingAnEmptyFolderRejectsRecycledInodesWhenBirthTimeIsAvailable(string area)
    {
        string path = Full(area == "memory" ? "memories" : "skills");
        Directory.CreateDirectory(path);
        var prior = FileAccessPolicy.Stamp(path, directory: true);
        var birth = FileAccessPolicy.DirectoryBirth(path);
        var plan = await Stage(area);
        Directory.Delete(path);
        Directory.CreateDirectory(path);
        if (prior == FileAccessPolicy.Stamp(path, directory: true) && birth == FileAccessPolicy.DirectoryBirth(path))
            return; // A filesystem without distinct birth times cannot distinguish a reused inode.
        await Conflict(plan);
        Assert.Empty(Directory.GetFileSystemEntries(path));
    }

    [Theory]
    [InlineData("memory", false)]
    [InlineData("skills", false)]
    [InlineData("memory", true)]
    [InlineData("skills", true)]
    public async Task ReplacingTheProfileOrItsParentInvalidatesEvenAnEmptyLibrary(string area, bool parent)
    {
        Directory.CreateDirectory(Home);
        var plan = await Stage(area);
        string selected = parent ? Full("..") : Home;
        var old = Path.Join(Root, "prior");
        Directory.Move(selected, old);
        Directory.CreateDirectory(selected);
        if (parent) Directory.Move(Path.Join(old, "default"), Home);
        await Conflict(plan);
        Assert.Empty(Directory.GetFileSystemEntries(Home));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("skills")]
    public async Task TheFirstExistingAncestorIsBoundEvenBeforeTheProfileExists(string area)
    {
        var parent = Directory.CreateDirectory(Full("..")).FullName;
        var plan = await Stage(area);
        Assert.False(Directory.Exists(Home));
        Directory.Move(parent, Path.Join(Root, "old"));
        Directory.CreateDirectory(parent);
        await Conflict(plan);
        Assert.False(Directory.Exists(Home));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("skills")]
    public async Task MissingCountsCannotBeDroppedOrTamperedWith(string area)
    {
        var plan = await Stage(area);
        foreach (var counts in new int[]?[] { null, [], [0], [1, 1], [-1], [1025], [int.MaxValue] })
            await Conflict(plan with { MissingParents = counts });
        Assert.False(Directory.Exists(Home));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("skills")]
    public async Task APreexistingProfileCannotIssueAnOfflineReceipt(string area)
    {
        Directory.CreateDirectory(Home);
        var plan = await Stage(area);
        var path = plan.Files[0].Path;
        var depth = path.Count(c => c == '/');
        Assert.Equal(depth, Assert.Single(plan.MissingParents!));
        var invalid = new[] { depth + 1 };
        Assert.Throws<InvalidDataException>(() =>
            LibraryIdentity.Capture(new FileAccessPolicy(Home), [path], missingParents: invalid));
        await Conflict(plan with { MissingParents = invalid });
        Assert.Empty(Directory.GetFileSystemEntries(Home));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachResourceBindsItsOwnDepthEvenWhenPathSortingChangesTheOrder(bool replace)
    {
        var catalog = new SkillCatalog(Home);
        string body = SkillCatalog.Template("first", "A guide.", "Check the output.");
        await catalog.SaveAsync("first", body, cancellationToken: Token);
        const string references = "skills/first/references";
        const string nested = "skills/first/scripts/checks";
        Directory.CreateDirectory(Full(references));
        var args = JsonSerializer.SerializeToElement(new
        {
            operations = new[]
            {
                new { action = "write_file", name = "first", file_path = "scripts/checks/run", file_content = "run" },
                new { action = "write_file", name = "first", file_path = "references/notes", file_content = "notes" }
            }
        });
        var inbox = new Inbox();
        await catalog.ManageAsync(args, Unexpected, Token, inbox: inbox);
        var plan = Assert.IsType<LibraryPlan>(inbox.Plan);
        Assert.Equal([0, 2, 0], plan.MissingParents!);
        Directory.CreateDirectory(Full(nested));
        File.WriteAllText(Full(nested + "/sibling"), "unrelated");
        await Conflict(plan with { MissingParents = [0, 0, 2] });
        await Conflict(plan with { MissingParents = [1, 2, 0] });
        if (replace)
        {
            Directory.Move(Full(references), Path.Join(Root, "prior"));
            Directory.CreateDirectory(Full(references));
            await Conflict(plan);
        }
        else
        {
            await Apply(plan);
            Assert.Equal("run", File.ReadAllText(Full(nested + "/run")));
            Assert.Equal("notes", File.ReadAllText(Full(references + "/notes")));
        }
        Assert.Equal("unrelated", File.ReadAllText(Full(nested + "/sibling")));
        Assert.Equal(body, catalog.Read("first"));
    }

    [Theory]
    [InlineData("memory", "memories")]
    [InlineData("skills", "skills")]
    public async Task AFolderCreatedWhileWaitingStillCannotBeALinkOrOrdinaryFile(string area, string path)
    {
        Directory.CreateDirectory(Home);
        var plan = await Stage(area);
        File.WriteAllText(Full(path), "unchanged");
        await Conflict(plan);
        Assert.Equal("unchanged", File.ReadAllText(Full(path)));
        if (OperatingSystem.IsWindows()) return;
        File.Delete(Full(path));
        Directory.CreateSymbolicLink(Full(path), Workspace);
        await Conflict(plan);
        Assert.Empty(Directory.GetFileSystemEntries(Workspace));
    }

    [Theory]
    [InlineData("memory", "memories", "memories/USER.md")]
    [InlineData("skills", "skills", "skills/other/SKILL.md")]
    public async Task ExistingParentCanGainAnUnrelatedSibling(string area, string path, string sibling)
    {
        Directory.CreateDirectory(Full(path));
        var plan = await Stage(area);
        Directory.CreateDirectory(Path.GetDirectoryName(Full(sibling))!);
        File.WriteAllText(Full(sibling), "unrelated");
        await Apply(plan);
        Assert.Equal("unrelated", File.ReadAllText(Full(sibling)));
        Assert.Equal(plan.Files[0].After, File.ReadAllBytes(Full(plan.Files[0].Path)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(".")]
    [InlineData("skills")]
    [InlineData("skills/work")]
    public async Task IndependentSkillsAndNotesMayInitializeSharedFoldersInEitherOrder(string? existing)
    {
        if (existing != null) Directory.CreateDirectory(Full(existing));
        var first = await Stage("skills", "first", "work");
        var second = await Stage("skills", "second", "work");
        var note = await Stage("memory");
        var order = existing is null or "skills" ? new[] { first, note, second } : [note, second, first];
        foreach (var plan in order) await Apply(plan);
        foreach (var plan in order)
            Assert.Equal(plan.Files[0].After, File.ReadAllBytes(Full(plan.Files[0].Path)));
    }

    [Theory]
    [InlineData("memory", "memories")]
    [InlineData("skills", "skills")]
    public async Task AnAncestorReplacedDuringLeaseContentionIsCheckedAgain(string area, string folder)
    {
        Directory.CreateDirectory(Full(folder));
        var plan = await Stage(area);
        Task publication;
        using (await LibraryLease.AcquireAsync(new FileAccessPolicy(Home), Token))
        {
            publication = Apply(plan);
            Assert.False(publication.IsCompleted);
            Directory.Move(Full(folder), Path.Join(Root, "old"));
            Directory.CreateDirectory(Full(folder));
        }
        await Assert.ThrowsAsync<LibraryConflictException>(() => publication);
        Assert.Empty(Directory.GetFileSystemEntries(Full(folder)));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("skills")]
    public async Task TheAppliedSnapshotCopiesTheReviewedCountsBeforeWaiting(string area)
    {
        var plan = await Stage(area);
        Task publication;
        using (await LibraryLease.AcquireAsync(new FileAccessPolicy(Home), Token))
        {
            publication = Apply(plan);
            Assert.False(publication.IsCompleted);
            plan.MissingParents![0] = int.MaxValue;
        }
        await publication;
        Assert.Equal(plan.Files[0].After, File.ReadAllBytes(Full(plan.Files[0].Path)));
    }
}
