using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Hermes.Tools.Tests;

public sealed partial class SkillProposalTests
{
    [Theory]
    [InlineData("move")]
    [InlineData("duplicate")]
    [InlineData("category-becomes-skill")]
    [InlineData("same-bytes-new-file")]
    [InlineData("same-length-and-time")]
    [InlineData("new-resource")]
    [InlineData("same-files-new-parent")]
    public async Task ChangedOrAmbiguousTargetsAreConflictsBeforeAnyPublication(string change)
    {
        Put();
        Put(Reference, "first");
        var plan = await Stage(Batch(Patch, Write("references/notes.md"), Write("assets/more.md")));
        var reference = Full(Reference);
        switch (change)
        {
            case "move":
                Directory.CreateDirectory(Full("skills/other"));
                Directory.Move(Full(Folder), Full("skills/other/review"));
                break;
            case "duplicate":
                Put("skills/other/review/SKILL.md");
                break;
            case "category-becomes-skill":
                Put("skills/testing/SKILL.md", SkillCatalog.Template(Category, "Category guide.", "New guide."));
                break;
            case "same-bytes-new-file":
                var old = File.GetLastWriteTimeUtc(reference);
                Put(Reference + ".new", "first");
                File.SetLastWriteTimeUtc(reference + ".new", old);
                File.Move(reference + ".new", reference, true);
                break;
            case "same-length-and-time":
                var stamp = File.GetLastWriteTimeUtc(reference);
                Put(Reference, "other");
                File.SetLastWriteTimeUtc(reference, stamp);
                break;
            case "new-resource":
                Put(Folder + "/assets/more.md", "manual content");
                break;
            case "same-files-new-parent":
                var parent = Path.GetDirectoryName(reference)!;
                Directory.Move(parent, parent + "-moved");
                Directory.CreateDirectory(parent);
                File.Move(Path.Join(parent + "-moved", "notes.md"), reference);
                break;
        }
        await Assert.ThrowsAsync<LibraryConflictException>(() => Catalog.ApplyPlanAsync(plan, Token));
        if (change == "move")
        {
            Assert.False(Directory.Exists(Full(Folder)));
            Assert.Equal(Encoded(Body), File.ReadAllBytes(Full("skills/other/review/SKILL.md")));
            return;
        }
        Assert.Equal(Encoded(Body), File.ReadAllBytes(Full(Main)));
        Assert.Equal(Encoded(change == "same-length-and-time" ? "other" : "first"), File.ReadAllBytes(reference));
        if (change == "new-resource")
            Assert.Equal(Encoded("manual content"), File.ReadAllBytes(Full(Folder + "/assets/more.md")));
        else
            Assert.False(File.Exists(Full(Folder + "/assets/more.md")));
    }

    [Theory]
    [InlineData("taken")]
    [InlineData("another-category")]
    [InlineData("category-is-skill")]
    [InlineData("category-replaced")]
    [InlineData("another-profile")]
    public async Task NewSkillCannotOverwriteOrRedirectAnApprovedLocation(string change)
    {
        string category = Full("skills/testing");
        if (change == "category-replaced") Directory.CreateDirectory(category);
        var plan = await Stage(Create);
        var catalog = Catalog;
        switch (change)
        {
            case "taken": Directory.CreateDirectory(Full(Folder)); break;
            case "another-category": Put("skills/dev/review/SKILL.md"); break;
            case "category-is-skill": Put("skills/testing/SKILL.md", "unrelated text"); break;
            case "category-replaced":
                Directory.Move(category, category + "-old");
                Directory.CreateDirectory(category);
                break;
            case "another-profile": catalog = new SkillCatalog(Path.Join(Root, "another-profile")); break;
        }
        await Assert.ThrowsAsync<LibraryConflictException>(() => catalog.ApplyPlanAsync(plan, Token));
        Assert.False(File.Exists(Full(Main)));
        Assert.False(File.Exists(Path.Join(Root, "another-profile", Main)));
    }

    [Fact]
    public async Task IncorrectCategoryAndMixedCategoryRequestsNeverStage()
    {
        var inbox = new Inbox();
        var wrong = new { action = "write_file", category = "other", name = Guide, file_path = "assets/data", file_content = "" };
        await Assert.ThrowsAsync<ArgumentException>(() => Request(Batch(Create, wrong), inbox));
        Put();
        await Assert.ThrowsAsync<ArgumentException>(() => Request(wrong, inbox));
        Assert.Null(inbox.Proposal);
        Assert.Equal(Body, Catalog.Read(Guide));
    }

    [Theory]
    [InlineData("parent")]
    [InlineData("main")]
    [InlineData("resource")]
    [InlineData("new-resource")]
    [InlineData("profile")]
    [InlineData("trash")]
    public async Task SwappedLinksAreRejectedUnderTheLease(string link)
    {
        if (OperatingSystem.IsWindows()) return;
        Put();
        Put(Reference, "before");
        var plan = await Stage(link == "trash" ? Archive : Batch(Patch, Write("references/notes.md"), Write("assets/new")));
        string selected = link switch
        {
            "profile" => Home, "trash" => Full("trash"), "parent" => Full(Folder),
            "main" => Full(Main), "resource" => Full(Reference), _ => Full(Folder + "/assets")
        };
        var other = Path.Join(Root, "other");
        if (link is "main" or "resource")
        {
            File.Move(selected, other);
            File.CreateSymbolicLink(selected, other);
        }
        else
        {
            if (Directory.Exists(selected)) Directory.Move(selected, other);
            else Directory.CreateDirectory(other);
            Directory.CreateSymbolicLink(selected, other);
        }
        await Assert.ThrowsAsync<LibraryConflictException>(() => Catalog.ApplyPlanAsync(plan, Token));
        Assert.Equal(Encoded(Body), File.ReadAllBytes(Full(Main)));
        Assert.Equal(Encoded("before"), File.ReadAllBytes(Full(Reference)));
        Assert.False(File.Exists(Full(Folder + "/assets/new")));
        if (link is "new-resource" or "trash") Assert.Empty(Directory.GetFileSystemEntries(other));
        if (link == "profile") Assert.False(Directory.Exists(Path.Join(other, "leases")));
    }

    [Fact]
    public async Task ApplyWaitsForTheOrdinaryLeaseBeforeRecheckingVersions()
    {
        Put();
        var plan = await Stage(Patch);
        var lease = await LibraryLease.AcquireAsync(new FileAccessPolicy(Home), Token);
        Task publication;
        using (lease)
        {
            publication = Catalog.ApplyPlanAsync(plan, Token);
            Assert.False(publication.IsCompleted);
            Put(Main, Body.Replace("output", "logs"));
        }
        await Assert.ThrowsAsync<LibraryConflictException>(() => publication);
        Assert.Equal(Body.Replace("output", "logs"), Catalog.Read(Guide));
    }

    [Fact]
    public async Task ApplyingUsesAPrivateCopyOfTheReviewedBytes()
    {
        Put();
        var plan = await Stage(Patch);
        var lease = await LibraryLease.AcquireAsync(new FileAccessPolicy(Home), Token);
        Task publication;
        using (lease)
        {
            publication = Catalog.ApplyPlanAsync(plan, Token);
            Assert.False(publication.IsCompleted);
            Array.Fill(plan.Files[0].After!, (byte)'x');
            plan.Files[0] = new("skills/other/SKILL.md", null, "wrong task"u8.ToArray());
        }
        await publication;
        Assert.Equal(Body.Replace("output", "result"), Catalog.Read(Guide));
        Assert.False(File.Exists(Full("skills/other/SKILL.md")));
    }

    [Fact]
    public async Task CancelledWorkNeverStagesOrPublishes()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var plan = await Stage(Create);
        var inbox = new Inbox();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Catalog.ManageAsync(JsonSerializer.SerializeToElement(Create), Unexpected, cts.Token, inbox: inbox));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Catalog.ApplyPlanAsync(plan, cts.Token));
        Assert.False(Directory.Exists(Home));
        Assert.Null(inbox.Proposal);
    }

    [Fact]
    public async Task PartialFailureRestoresReplacedAndRemovedFilesAndDropsNewlyCreatedDirectories()
    {
        if (OperatingSystem.IsWindows() || EffectiveUser() == 0) return;
        Put();
        Put(Reference, "earlier");
        Put(Folder + "/templates/removed", "restore me");
        Put(Folder + "/assets/blocked", "untouched");
        var blocked = Full(Folder + "/assets");
        var priorMode = File.GetUnixFileMode(blocked);
        var plan = await Stage(Batch(Patch, Write("references/notes.md"), Remove("templates/removed"),
            Write("scripts/new/data"), Write("assets/blocked")));
        try
        {
            File.SetUnixFileMode(blocked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            await Assert.ThrowsAnyAsync<UnauthorizedAccessException>(() => Catalog.ApplyPlanAsync(plan, Token));
        }
        finally { File.SetUnixFileMode(blocked, priorMode); }
        Assert.Equal(Encoded(Body), File.ReadAllBytes(Full(Main)));
        Assert.Equal(Encoded("earlier"), File.ReadAllBytes(Full(Reference)));
        Assert.Equal(Encoded("restore me"), File.ReadAllBytes(Full(Folder + "/templates/removed")));
        Assert.Equal(Encoded("untouched"), File.ReadAllBytes(Full(Folder + "/assets/blocked")));
        Assert.False(Directory.Exists(Full(Folder + "/scripts")));
        Assert.Empty(Directory.GetFiles(Full(Folder), ".hermes-tmp-*", SearchOption.AllDirectories));
        Assert.False(File.Exists(Full("skills/.usage.json")));
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveUser();
}
