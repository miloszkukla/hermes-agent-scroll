using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed partial class SkillProposalTests : ToolFixture
{
    private const string Guide = "review";
    private const string Category = "testing";
    private const string Folder = "skills/testing/review";
    private const string Main = Folder + "/SKILL.md";
    private const string Reference = Folder + "/references/notes.md";
    private static readonly string Body = SkillCatalog.Template(Guide, "Local checks.", "Check the output.").ReplaceLineEndings("\r\n");
    private static readonly ApprovalHandler Unexpected = (_, _) =>
        throw new Xunit.Sdk.XunitException("A staged request must never ask for inline approval.");
    private static readonly object Archive = new { action = "delete", name = Guide };
    private static readonly object Create = new { action = "create", name = Guide, category = Category, content = Body };
    private static readonly object Patch = new { action = "patch", name = Guide, old_string = "output", new_string = "result" };

    private sealed class Inbox(bool enabled = true) : ILibraryInbox
    {
        public LibraryPlan? Proposal { get; private set; }

        public bool Enabled(string area)
        {
            Assert.Equal("skills", area);
            return enabled;
        }

        public ToolResult Stage(LibraryPlan plan, CancellationToken token)
        {
            Assert.True(enabled);
            Assert.Null(Proposal);
            token.ThrowIfCancellationRequested();
            Proposal = plan;
            return ToolJson.Result(new { pending = true });
        }
    }

    private SkillCatalog Catalog => new(Home);
    private string Full(string path) => Path.Combine(Home, path);
    private static byte[] Encoded(string text) => [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(text)];
    private static object Write(string path, string content = "new text") =>
        new { action = "write_file", name = Guide, file_path = path, file_content = content };
    private static object Remove(string path) => new { action = "remove_file", name = Guide, file_path = path };
    private static object Batch(params object[] operations) => new { operations };

    private byte[] Put(string path = Main, string? content = null)
    {
        var bytes = Encoded(content ?? Body);
        Directory.CreateDirectory(Path.GetDirectoryName(Full(path))!);
        File.WriteAllBytes(Full(path), bytes);
        return bytes;
    }

    private Task<ToolResult> Request(object args, Inbox inbox, bool teaching = false) =>
        Catalog.ManageAsync(JsonSerializer.SerializeToElement(args), Unexpected, Token, teaching, inbox);

    private async Task<LibraryPlan> Stage(object args, bool teaching = false)
    {
        var inbox = new Inbox();
        var result = await Request(args, inbox, teaching);
        Assert.False(result.IsError, result.Content);
        Assert.Contains("pending", result.Content);
        return RoundTrip(inbox);
    }

    private LibraryPlan RoundTrip(Inbox inbox)
    {
        var plan = Assert.IsType<LibraryPlan>(inbox.Proposal);
        string payload = JsonSerializer.Serialize(plan);
        Assert.DoesNotContain(Home, payload);
        Assert.DoesNotContain("old_string", payload);
        var copy = JsonSerializer.Deserialize<LibraryPlan>(payload)!;
        Catalog.ValidatePlan(copy);
        Assert.Equal("skills", copy.Area);
        Assert.Equal(Guide, copy.Target);
        Assert.Equal(Category, copy.Category);
        Assert.Equal(Main, copy.Files[0].Path);
        Assert.Matches("^[a-f0-9]{64}$", copy.Identity!);
        return copy;
    }

    [Theory]
    [InlineData(true, "learn")]
    [InlineData(false, "agent")]
    public async Task CreatingABatchStagesFinalVersionsAndPublishesOnlyAfterReview(bool teaching, string creator)
    {
        var plan = await Stage(Batch(Create, Write("references/notes.md", "draft"),
            Write("references/notes.md", "final"), Patch), teaching);
        Assert.False(Directory.Exists(Home));
        Assert.Equal("create", plan.Action);
        Assert.Equal(teaching, plan.Teaching);
        Assert.Equal([Main, Reference], plan.Files.Select(f => f.Path));
        Assert.All(plan.Files, f => Assert.Null(f.Before));
        Assert.Equal(Encoding.UTF8.GetBytes(Body.Replace("output", "result")), plan.Files[0].After);
        Assert.Equal("final"u8.ToArray(), plan.Files[1].After);
        await Catalog.ApplyPlanAsync(plan, Token);
        Assert.Equal("final", Catalog.Read("testing/review", "references/notes.md"));
        Assert.Equal(Body.Replace("output", "result"), Catalog.Read(Guide));
        Assert.Contains(creator, File.ReadAllText(Full("skills/.usage.json")));
        await Assert.ThrowsAsync<LibraryConflictException>(() => Catalog.ApplyPlanAsync(plan, Token));
    }

    [Fact]
    public async Task UpdateBindsOriginalBytesAndPreservesBomsAndNewlines()
    {
        var guide = Put();
        var old = Put(Reference, "previous\r\n");
        Put(Folder + "/assets/removed.md", "obsolete");
        var plan = await Stage(Batch(Write("references/notes.md"), Patch, Remove("assets/removed.md")));
        Assert.Equal("update", plan.Action);
        Assert.Equal(guide, plan.Files[0].Before);
        Assert.Equal(old, plan.Files[1].Before);
        Assert.Null(plan.Files[2].After);
        Assert.Equal(guide, File.ReadAllBytes(Full(Main)));
        Assert.Equal(old, File.ReadAllBytes(Full(Reference)));
        await Catalog.ApplyPlanAsync(plan, Token);
        Assert.Equal(Encoded(Body.Replace("output", "result")), File.ReadAllBytes(Full(Main)));
        Assert.Equal(Encoded("new text"), File.ReadAllBytes(Full(Reference)));
        Assert.False(File.Exists(Full(Folder + "/assets/removed.md")));
    }

    [Fact]
    public async Task AReferenceOnlyEditRetainsAnUnmodifiedGuideAndRejectsChangedBOM()
    {
        var prior = Put();
        var plan = await Stage(Write("references/notes.md"));
        Assert.Equal(prior, plan.Files[0].Before);
        Assert.Equal(prior, plan.Files[0].After);
        File.WriteAllText(Full(Main), Body);
        await Assert.ThrowsAsync<LibraryConflictException>(() => Catalog.ApplyPlanAsync(plan, Token));
        Assert.False(File.Exists(Full(Reference)));
        Assert.Equal(Encoding.UTF8.GetBytes(Body), File.ReadAllBytes(Full(Main)));
    }

    [Fact]
    public async Task DisabledAndNoChangeRequestsKeepInlineSemantics()
    {
        var inbox = new Inbox(false);
        var args = JsonSerializer.SerializeToElement(Create);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Catalog.ManageAsync(args, Deny, Token, inbox: inbox));
        Assert.False(Directory.Exists(Home));
        Assert.False((await Catalog.ManageAsync(args, Allow, Token, inbox: inbox)).IsError);
        Assert.Equal(Body, Catalog.Read(Guide));
        Assert.Null(inbox.Proposal);

        var enabled = new Inbox();
        var result = await Request(new { action = "patch", name = Guide, content = Body }, enabled);
        Assert.Contains("no_change", result.Content);
        Assert.Null(enabled.Proposal);
    }

    [Fact]
    public async Task StagedLessonsAreAppendOnlyAndPreserveOriginalBytes()
    {
        var prior = Put();
        const string lesson = "Also check the logs.";
        var inbox = new Inbox();
        var source = Catalog.ReadForLesson(Guide);
        Assert.False((await Catalog.AppendLessonAsync(source, lesson, Unexpected, Token, inbox)).IsError);
        var plan = RoundTrip(inbox);
        Assert.Equal("lesson", plan.Action);
        var item = Assert.Single(plan.Files);
        Assert.Equal(prior, item.Before);
        Assert.Equal(Encoded(Body + "\r\n" + lesson + "\r\n"), item.After);
        Assert.Equal(prior, File.ReadAllBytes(Full(Main)));
        await Catalog.ApplyPlanAsync(plan, Token);
        Assert.Equal(item.After, File.ReadAllBytes(Full(Main)));
        Assert.True((await Catalog.AppendLessonAsync(source, "Another note.", Unexpected, Token, inbox)).IsError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LessonsRefuseReplacedSourcesEvenWithIdenticalBytes(bool staged)
    {
        var prior = Put();
        var source = Catalog.ReadForLesson(Guide);
        Put(Main + ".new");
        File.Move(Full(Main + ".new"), Full(Main), true);
        var inbox = new Inbox(staged);
        Assert.True((await Catalog.AppendLessonAsync(source, "Check the logs.", Unexpected, Token, inbox)).IsError);
        Assert.Null(inbox.Proposal);
        Assert.Equal(prior, File.ReadAllBytes(Full(Main)));
    }

    [Fact]
    public async Task ApprovalStillWorksForInlineLessons()
    {
        Put();
        var source = Catalog.ReadForLesson(Guide);
        var inline = new Inbox(false);
        Assert.False((await Catalog.AppendLessonAsync(source, "Check the logs.", Allow, Token, inline)).IsError);
        Assert.Null(inline.Proposal);
        Assert.Equal(Encoded(Body + "\r\nCheck the logs.\r\n"), File.ReadAllBytes(Full(Main)));
    }
}
