using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed partial class MemoryPlanTests : ToolFixture
{
    private sealed class Inbox(bool enabled = true) : ILibraryInbox
    {
        public List<LibraryPlan> Plans { get; } = [];

        public bool Enabled(string area)
        {
            Assert.Equal("memory", area);
            return enabled;
        }

        public ToolResult Stage(LibraryPlan plan, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Plans.Add(plan);
            return ToolJson.Result(new { staged = true });
        }
    }

    private string Notes => Path.Join(Home, "memories");
    private string PathFor(string target) => Path.Join(Notes, target == "memory" ? "MEMORY.md" : "USER.md");

    private string Put(string text, string target = "memory", bool bom = false)
    {
        Directory.CreateDirectory(Notes);
        string file = PathFor(target);
        File.WriteAllText(file, text, new UTF8Encoding(bom, true));
        return file;
    }

    private static Task<bool> NoApproval(ApprovalRequest request, CancellationToken token) =>
        throw new InvalidOperationException("Staging must not ask for live approval.");

    private async Task<LibraryPlan> Stage(object args)
    {
        var inbox = new Inbox();
        var result = await new MemoryStore(Home).ExecuteAsync(JsonSerializer.SerializeToElement(args), NoApproval, Token, inbox);
        Assert.True(JsonSerializer.Deserialize<JsonElement>(result.Content).GetProperty("staged").GetBoolean());
        var plan = Assert.Single(inbox.Plans);
        var serialized = JsonSerializer.Serialize(plan);
        Assert.DoesNotContain(Home, serialized);
        return JsonSerializer.Deserialize<LibraryPlan>(serialized)!;
    }

    private Task<LibraryPlan> Add(string content = "use metric", string target = "memory") =>
        Stage(new { target, action = "add", content });

    [Theory]
    [InlineData("memory", "memories/MEMORY.md")]
    [InlineData("user", "memories/USER.md")]
    public async Task AnAdditionNeedsNoLibraryFilesBeforeASeparateApply(string target, string relative)
    {
        var plan = await Add("use metric", target);
        Assert.False(Directory.Exists(Home));
        Assert.Equal("memory", plan.Area);
        Assert.Equal(target, plan.Target);
        Assert.Equal("update", plan.Action);
        Assert.Null(plan.Category);
        Assert.False(plan.Teaching);
        Assert.Matches("^[0-9a-f]{64}$", plan.Identity!);
        var file = Assert.Single(plan.Files);
        Assert.Equal(relative, file.Path);
        Assert.Null(file.Before);
        Assert.Equal("use metric"u8.ToArray(), file.After);

        var memory = new MemoryStore(Home);
        memory.ValidatePlan(plan);
        Assert.False(Directory.Exists(Home));
        Assert.Empty(memory.Read(target));
        await memory.ApplyPlanAsync(plan, Token);
        Assert.Equal("use metric", Assert.Single(memory.Read(target)));
        Assert.Empty(memory.Read(target == "memory" ? "user" : "memory"));
        if (!OperatingSystem.IsWindows()) Assert.Equal((UnixFileMode)0x180, File.GetUnixFileMode(PathFor(target)));
        await Assert.ThrowsAsync<LibraryConflictException>(() => memory.ApplyPlanAsync(plan, Token));
    }

    [Fact]
    public async Task WorkspaceToolReturnsTheStageReceiptWithoutAdvertisingNewNotes()
    {
        var inbox = new Inbox();
        using var tools = new WorkspaceTools(Home, null, NoApproval) { Inbox = inbox };
        var receipt = await Run(tools, "memory", new { target = "memory", action = "add", content = "pending fact" });
        Assert.True(receipt.GetProperty("staged").GetBoolean());
        Assert.DoesNotContain("pending fact", tools.BuildSystemPrompt());
        Assert.False(Directory.Exists(Home));
        await tools.Memory.ApplyPlanAsync(Assert.Single(inbox.Plans), Token);
        Assert.Contains("pending fact", tools.BuildSystemPrompt());
    }

    [Fact]
    public async Task AnAbsentNoteCannotBeApprovedInAnotherProfile()
    {
        var plan = await Add();
        var other = Path.Join(Root, "profiles", "other");
        var memory = new MemoryStore(other);
        memory.ValidatePlan(plan);
        await Assert.ThrowsAsync<LibraryConflictException>(() => memory.ApplyPlanAsync(plan, Token));
        Assert.False(Directory.Exists(other));
        Assert.False(Directory.Exists(Home));
    }

    [Fact]
    public async Task IndependentlyProposedNotesCanShareANewSafeDirectory()
    {
        var user = await Add("prefers German", "user");
        var fact = await Add("use metric");
        var memory = new MemoryStore(Home);
        await memory.ApplyPlanAsync(user, Token);
        await memory.ApplyPlanAsync(fact, Token);
        Assert.Equal("prefers German", Assert.Single(memory.Read("user")));
        Assert.Equal("use metric", Assert.Single(memory.Read("memory")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BatchStagesOneExactImageAndPreservesTheBomAndFileMode(bool bom)
    {
        var path = Put("old note\r\n§\r\nsecond\r\n§\r\nlast", bom: bom);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, (UnixFileMode)0x1B4);
        var before = File.ReadAllBytes(path);
        var plan = await Stage(new
        {
            target = "memory",
            operations = new object[]
            {
                new { action = "patch", old_text = "old", new_text = "corrected" },
                new { action = "replace", old_text = "second", content = "replaced" },
                new { action = "remove", old_text = "last" },
                new { action = "add", content = "third" },
                new { action = "add", content = "third" }
            }
        });
        var file = Assert.Single(plan.Files);
        Assert.Equal(before, file.Before);
        Assert.Equal(before, File.ReadAllBytes(path));
        var after = Encoding.UTF8.GetBytes("corrected note\n§\nreplaced\n§\nthird");
        if (bom) after = [.. Encoding.UTF8.Preamble, .. after];
        Assert.Equal(after, file.After);
        await new MemoryStore(Home).ApplyPlanAsync(plan, Token);
        Assert.Equal(after, File.ReadAllBytes(path));
        if (!OperatingSystem.IsWindows()) Assert.Equal((UnixFileMode)0x1B4, File.GetUnixFileMode(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingTheLastNoteEmptiesTheFileWithoutDeletingIt(bool bom)
    {
        var path = Put("temporary", "user", bom);
        var plan = await Stage(new { target = "user", action = "remove", old_text = "temporary" });
        var expected = bom ? Encoding.UTF8.Preamble.ToArray() : [];
        Assert.Equal(expected, Assert.Single(plan.Files).After);
        await new MemoryStore(Home).ApplyPlanAsync(plan, Token);
        Assert.Equal(expected, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task NoChangeRetainsTheOriginalToolResultAndBytes()
    {
        var path = Put("use metric\r\n", bom: true);
        var original = File.ReadAllBytes(path);
        var inbox = new Inbox();
        var args = JsonSerializer.SerializeToElement(new { target = "memory", action = "add", content = "use metric" });
        var result = await new MemoryStore(Home).ExecuteAsync(args, NoApproval, Token, inbox);
        Assert.True(JsonSerializer.Deserialize<JsonElement>(result.Content).GetProperty("done").GetBoolean());
        Assert.Empty(inbox.Plans);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.False(Directory.Exists(Path.Join(Home, "leases")));
    }

    [Fact]
    public async Task DisabledStagingStillRequiresLiveApprovalAndRechecksTheCurrentContents()
    {
        var memory = new MemoryStore(Home);
        var inbox = new Inbox(false);
        var args = JsonSerializer.SerializeToElement(new { target = "user", action = "add", content = "use metric" });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => memory.ExecuteAsync(args, Deny, Token, inbox));
        Assert.False(Directory.Exists(Home));
        await Assert.ThrowsAsync<IOException>(() => memory.ExecuteAsync(args, (_, _) =>
        {
            Put("human edit", "user");
            return Task.FromResult(true);
        }, Token, inbox));
        Assert.Equal("human edit", Assert.Single(memory.Read("user")));
        var allowed = await memory.ExecuteAsync(args, Allow, Token, inbox);
        Assert.False(allowed.IsError);
        Assert.Equal(["human edit", "use metric"], memory.Read("user"));
        Assert.Empty(inbox.Plans);
    }

    [Fact]
    public async Task OversizeExternalNotesCanStillShrinkButCannotGrow()
    {
        Put(new string('a', MemoryStore.UserLimit + 5), "user");
        var smaller = new string('b', MemoryStore.UserLimit + 1);
        await Assert.ThrowsAsync<ArgumentException>(() => Add("overflow", "user"));
        var plan = await Stage(new { target = "user", action = "replace", old_text = "aaaa", content = smaller });
        var memory = new MemoryStore(Home);
        await memory.ApplyPlanAsync(plan, Token);
        Assert.Equal(smaller, Assert.Single(memory.Read("user")));
        await Assert.ThrowsAsync<ArgumentException>(() => Add("overflow", "user"));
    }

    [Theory]
    [InlineData("first\n§\nfirst note", "first")]
    [InlineData("twice twice", "twice")]
    [InlineData("note", "absent")]
    public async Task InvalidSelectorsAbortTheWholeBatchBeforeStaging(string original, string selector)
    {
        var path = Put(original);
        var inbox = new Inbox();
        var args = JsonSerializer.SerializeToElement(new
        {
            target = "memory",
            operations = new object[]
            {
                new { action = "add", content = "new" },
                new { action = "patch", old_text = selector, content = "replacement" }
            }
        });
        await Assert.ThrowsAsync<ArgumentException>(() => new MemoryStore(Home).ExecuteAsync(args, NoApproval, Token, inbox));
        Assert.Empty(inbox.Plans);
        Assert.Equal(original, File.ReadAllText(path));
    }
}
