using System.Text;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class PlanFileWriterTests : ToolFixture
{
    private string Metadata => Path.Join(Workspace, ".hermes");
    private string Plans => Path.Join(Metadata, "plans");
    private const string Markdown = "# Short plan\r\n\r\n1. Review π\n2. Keep the final tab\t";
    private static readonly ApprovalHandler Unexpected = (_, _) =>
        throw new Xunit.Sdk.XunitException("An invalid plan must not reach approval.");

    private static string ApprovedPath(ApprovalRequest request)
    {
        Assert.Equal("save_plan", request.ToolName);
        const string prefix = "Save plan as ";
        Assert.StartsWith(prefix, request.Description);
        return request.Description[prefix.Length..];
    }

    [Fact]
    public async Task ReviewsTheExactGeneratedPathAndWritesOnlyTheApprovedBytes()
    {
        var requests = new List<ApprovalRequest>();
        var target = await PlanFileWriter.WriteAsync(Workspace, Home, Markdown, (request, token) =>
        {
            requests.Add(request);
            Assert.Equal(Token, token);
            Assert.False(Directory.Exists(Metadata));
            return Task.FromResult(true);
        }, Token);

        var review = Assert.Single(requests);
        Assert.Equal(Markdown, review.Details);
        Assert.Equal(ApprovedPath(review), target);
        Assert.Equal(Plans, Path.GetDirectoryName(target));
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}_\d{6}-plan-[a-f0-9]{32}\.md$", Path.GetFileName(target));
        Assert.Equal(Encoding.UTF8.GetBytes(Markdown), File.ReadAllBytes(target));
        Assert.Equal(target, Assert.Single(Directory.EnumerateFiles(Workspace, "*", SearchOption.AllDirectories)));
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(target));
        foreach (var directory in new[] { Metadata, Plans })
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(directory));
    }

    [Fact]
    public async Task ExistingPlansAndOtherMetadataStayUntouched()
    {
        string prior = Seed(".hermes/plans/notes.md", "hand written");
        string settings = Seed(".hermes/settings.yaml", "existing data");
        string a = await PlanFileWriter.WriteAsync(Workspace, Home, Markdown, Allow, Token);
        string b = await PlanFileWriter.WriteAsync(Workspace, Home, Markdown, Allow, Token);
        Assert.NotEqual(a, b);
        Assert.Equal("hand written", File.ReadAllText(prior));
        Assert.Equal("existing data", File.ReadAllText(settings));
        Assert.Equal(3, Directory.GetFiles(Plans).Length);
        Assert.Equal(Markdown, File.ReadAllText(a));
        Assert.Equal(Markdown, File.ReadAllText(b));
    }

    [Fact]
    public async Task SavingAPlanDoesNotRegisterAModelToolOrExposeTheFolder()
    {
        string target = await PlanFileWriter.WriteAsync(Workspace, Home, "plan-private-text", Allow, Token);
        await using var tools = new WorkspaceTools(Home, Workspace, Unexpected);
        Assert.DoesNotContain(tools.Definitions, definition => definition.Name is "save_plan" or "plan");
        Assert.True((await Call(tools, "save_plan", new { content = Markdown })).IsError);
        Assert.True((await Call(tools, "read_file", new { path = target })).IsError);
        Assert.True((await Call(tools, "read_file", new { path = ".hermes/plans" })).IsError);
        Assert.True((await Call(tools, "write_file", new { path = ".hermes/plans/extra.md", content = "new" })).IsError);
        Assert.True((await Call(tools, "patch", new { path = target, old_string = "plan-private-text", new_string = "override" })).IsError);
        var results = await Run(tools, "search_files", new { pattern = "plan-private-text" });
        Assert.Equal(0, results.GetProperty("total_count").GetInt32());
        Assert.Empty(tools.Checkpoints);
        Assert.Equal(target, Assert.Single(Directory.GetFiles(Plans)));
        Assert.Equal("plan-private-text", File.ReadAllText(target));
    }

    [Fact]
    public async Task DeclineIsDistinctFromAnInvalidBoundaryAndDoesNotCreateFolders()
    {
        await Assert.ThrowsAsync<PlanDeclinedException>(() =>
            PlanFileWriter.WriteAsync(Workspace, Home, Markdown, Deny, Token));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            PlanFileWriter.WriteAsync(Workspace, Home, Markdown, null!, Token));
        Assert.Empty(Directory.GetFileSystemEntries(Workspace));
    }

    [Fact]
    public async Task TheSizeBudgetCountsUtf8BytesWithoutClipping()
    {
        string exact = new('λ', PlanFileWriter.MaxBytes / 2);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            PlanFileWriter.WriteAsync(Workspace, Home, exact + "x", Unexpected, Token));
        string target = await PlanFileWriter.WriteAsync(Workspace, Home, exact, (request, _) =>
        {
            Assert.Equal(exact, request.Details);
            return Task.FromResult(true);
        }, Token);
        Assert.Equal(PlanFileWriter.MaxBytes, new FileInfo(target).Length);
        Assert.Equal(exact, File.ReadAllText(target));
    }

    [Fact]
    public async Task MalformedAndHiddenTextCannotChangeWhatIsReviewed()
    {
        foreach (string value in new[] { "", " \r\n", "a\0b", "\u001b[2J", "one\u202Etwo", "\u2066hidden",
                     "broken \udfff", "broken \ud800", new string('a', PlanFileWriter.MaxBytes + 1) })
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                PlanFileWriter.WriteAsync(Workspace, Home, value, Unexpected, Token));
        Assert.False(Directory.Exists(Metadata));
    }

    [Theory]
    [InlineData("profiles/default")]
    [InlineData("profiles/default/project")]
    [InlineData("profiles/other")]
    [InlineData("profiles/other/project")]
    [InlineData("workspace/.hermes")]
    [InlineData("workspace/.hermes/plans")]
    [InlineData("workspace/.ssh/project")]
    public async Task ProtectedWorkspaceRootsAreRefusedBeforeReview(string path)
    {
        var project = Directory.CreateDirectory(Path.Combine(Root, path));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            PlanFileWriter.WriteAsync(project.FullName, Home, Markdown, Unexpected, Token));
        Assert.Empty(project.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task ACommonParentDoesNotGrantAccessToChildProfiles()
    {
        var target = await PlanFileWriter.WriteAsync(Root, Home, Markdown, Allow, Token);
        Assert.Equal(Path.Join(Root, ".hermes", "plans"), Path.GetDirectoryName(target));
        Assert.False(Directory.Exists(Home));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            PlanFileWriter.WriteAsync(Workspace, Metadata, Markdown, Unexpected, Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            PlanFileWriter.WriteAsync(Workspace, Plans, Markdown, Unexpected, Token));
    }

    [Fact]
    public async Task MissingUnsafeAndAmbiguousWorkspacesFailBeforePrompting()
    {
        await Assert.ThrowsAnyAsync<IOException>(() =>
            PlanFileWriter.WriteAsync(Path.Join(Root, "missing"), Home, Markdown, Unexpected, Token));
        foreach (var project in new[] { ".", Path.Join(Workspace, "..", "workspace"), Workspace + "\nunsafe", Workspace + "\u2028other" })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                PlanFileWriter.WriteAsync(project, Home, Markdown, Unexpected, Token));
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            PlanFileWriter.WriteAsync(Workspace + "\ud800", Home, Markdown, Unexpected, Token));
        Assert.False(Directory.Exists(Metadata));
    }

    [Theory]
    [InlineData(".hermes")]
    [InlineData(".hermes/plans")]
    public async Task NonDirectoryParentsPreventApproval(string path)
    {
        var file = Seed(path, "existing");
        await Assert.ThrowsAnyAsync<IOException>(() =>
            PlanFileWriter.WriteAsync(Workspace, Home, Markdown, Unexpected, Token));
        Assert.Equal("existing", File.ReadAllText(file));
    }
}
