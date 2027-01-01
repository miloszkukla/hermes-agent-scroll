namespace Hermes.Tools.Tests;

public sealed partial class SkillProposalTests
{
    [Fact]
    public async Task DeletingOneResourceCannotBeInterpretedAsArchivingTheGuide()
    {
        var original = Put();
        Put(Reference, "retain");
        var inbox = new Inbox();
        var request = new { action = "delete", name = Guide, file_path = "references/notes.md" };
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Request(request, inbox));
        Assert.Contains("remove_file", error.Message);
        Assert.Null(inbox.Proposal);
        Assert.Equal(original, File.ReadAllBytes(Full(Main)));
    }

    [Fact]
    public async Task ArchiveRequiresTheWholeManifestAndPreservesEveryByte()
    {
        var originals = new Dictionary<string, byte[]>
        {
            [Main] = Put(),
            [Reference] = Put(Reference, "notes\r\n"),
            [Folder + "/templates/nested/text.md"] = Put(Folder + "/templates/nested/text.md", "notes\n"),
            [Folder + "/scripts/sample.py"] = Put(Folder + "/scripts/sample.py", "raise Exception('never execute')"),
            [Folder + "/README.md"] = Put(Folder + "/README.md", "Guide notes"),
            [Folder + "/LICENSE"] = Put(Folder + "/LICENSE", "License text"),
            [Folder + "/assets/empty"] = []
        };
        Directory.CreateDirectory(Full(Folder + "/assets"));
        File.WriteAllBytes(Full(Folder + "/assets/empty"), []);
        var plan = await Stage(Archive);
        Assert.Equal("archive", plan.Action);
        Assert.Equal(originals.Count, plan.Files.Length);
        Assert.False(Directory.Exists(Full("trash")));
        foreach (var file in plan.Files)
        {
            Assert.Null(file.After);
            Assert.Equal(originals[file.Path], file.Before);
            Assert.Equal(file.Before, File.ReadAllBytes(Full(file.Path)));
        }

        await Catalog.ApplyPlanAsync(plan, Token);
        Assert.False(Directory.Exists(Full(Folder)));
        var archive = Assert.Single(Directory.GetDirectories(Full("trash/skills")));
        foreach (var (path, bytes) in originals)
            Assert.Equal(bytes, File.ReadAllBytes(Path.Join(archive, path[(Folder.Length + 1)..])));
        Assert.Contains("archived", File.ReadAllText(Full("skills/.usage.json")));
    }

    [Theory]
    [InlineData("added")]
    [InlineData("removed")]
    [InlineData("changed")]
    [InlineData("hidden")]
    [InlineData("new-empty-folder")]
    [InlineData("unlisted")]
    public async Task ArchivesRejectStaleIncompleteAndExtendedManifests(string change)
    {
        var prior = Put();
        Put(Reference, "prior");
        var plan = await Stage(Archive);
        switch (change)
        {
            case "added": Put(Folder + "/references/added", "unexpected"); break;
            case "removed": File.Delete(Full(Reference)); break;
            case "changed": Put(Reference, "new"); break;
            case "hidden": Put(Folder + "/.hidden", "hidden"); break;
            case "new-empty-folder": Directory.CreateDirectory(Full(Folder + "/templates")); break;
            case "unlisted": plan = plan with { Files = [plan.Files[0]] }; break;
        }
        await Assert.ThrowsAsync<LibraryConflictException>(() => Catalog.ApplyPlanAsync(plan, Token));
        Assert.False(Directory.Exists(Full("trash")));
        Assert.Equal(prior, File.ReadAllBytes(Full(Main)));
    }

    [Theory]
    [InlineData("trash")]
    [InlineData("trash/skills")]
    public async Task ArchiveRequiresASafeTrashDestinationBeforeAnyMove(string path)
    {
        var original = Put();
        var plan = await Stage(Archive);
        var blocker = Put(path, "unexpected file");
        await Assert.ThrowsAsync<LibraryConflictException>(() => Catalog.ApplyPlanAsync(plan, Token));
        Assert.Equal(blocker, File.ReadAllBytes(Full(path)));
        Assert.Equal(original, File.ReadAllBytes(Full(Main)));
    }

    [Theory]
    [InlineData("binary")]
    [InlineData("malformed-utf8")]
    [InlineData("hidden")]
    [InlineData("secret")]
    [InlineData("unknown")]
    [InlineData("oversized")]
    [InlineData("too-many")]
    [InlineData("cumulative")]
    public async Task UnsupportedArchiveResourcesKeepTheGuideAndGiveActionableErrors(string issue)
    {
        var original = Put();
        Put(Reference, "script text");
        switch (issue)
        {
            case "binary": File.WriteAllBytes(Full(Reference), [1, 0, 2]); break;
            case "malformed-utf8": File.WriteAllBytes(Full(Reference), [0xC0, 0x80]); break;
            case "hidden": Put(Folder + "/references/.local", "private"); break;
            case "secret": Put(Reference, "api_key = \"sensitive-example\""); break;
            case "unknown": Put(Folder + "/other/notes.md", "unsupported"); break;
            case "oversized": File.WriteAllText(Full(Reference), new string('x', 256 * 1024 + 1)); break;
            case "too-many":
                for (int i = 0; i < 63; i++) Put(Folder + $"/references/other-{i}", "");
                break;
            case "cumulative":
                for (int i = 0; i < 4; i++) Put(Folder + $"/references/size-{i}", new string('x', 256 * 1024 - 3));
                break;
        }
        var inbox = new Inbox();
        var result = await Request(Archive, inbox);
        Assert.True(result.IsError);
        Assert.Contains("complete skill", result.Content);
        Assert.Contains("64 UTF-8 files", result.Content);
        Assert.DoesNotContain("sensitive-example", result.Content);
        Assert.DoesNotContain(Home, result.Content);
        Assert.Null(inbox.Proposal);
        Assert.Equal(original, File.ReadAllBytes(Full(Main)));
        Assert.False(Directory.Exists(Full("trash")));
    }

    [Fact]
    public async Task ArchiveNeverFollowsReferencesOrReadsThroughASecondHardlink()
    {
        if (OperatingSystem.IsWindows()) return;
        Put();
        string outside = Seed("private.md", "outside text");
        Directory.CreateDirectory(Full(Folder + "/references"));
        foreach (var kind in new[] { "symlink", "hardlink", "fifo" })
        {
            var path = Full(Reference);
            if (kind == "symlink") File.CreateSymbolicLink(path, outside);
            else if (kind == "hardlink") Assert.Equal(0, MakeLink(outside, path));
            else Assert.Equal(0, MakeFifo(path, 0x180));
            var inbox = new Inbox();
            var result = await Request(Archive, inbox);
            Assert.True(result.IsError);
            Assert.DoesNotContain("outside text", result.Content);
            Assert.Null(inbox.Proposal);
            File.Delete(path);
        }
        Directory.Delete(Full(Folder + "/references"));
        Directory.CreateSymbolicLink(Full(Folder + "/references"), Workspace);
        var rejected = new Inbox();
        Assert.True((await Request(Archive, rejected)).IsError);
        Assert.Null(rejected.Proposal);
        Assert.Equal("outside text", File.ReadAllText(outside));
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "link")]
    private static extern int MakeLink(string source, string destination);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakeFifo(string path, uint mode);
}
