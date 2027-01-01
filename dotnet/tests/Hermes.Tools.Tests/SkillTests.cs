namespace Hermes.Tools.Tests;

public sealed class SkillTests : ToolFixture
{
    [Theory]
    [InlineData("name: &a guide\ndescription: *a")]
    [InlineData("name: guide\nmetadata: &a [*a]")]
    [InlineData("name: one\n---\nname: two")]
    [InlineData("[guide]")]
    [InlineData("name: [")]
    [InlineData("")]
    public void HeaderRejectsMalformedMappingsAndAliases(string header)
    {
        Assert.Throws<ArgumentException>(() => SkillCatalog.ParseHeader(header));
    }

    [Fact]
    public void HeaderChecksInputSizeAndDepthBeforeBuildingTheYamlGraph()
    {
        static string Nested(int levels) => "metadata: " + new string('[', levels) + "value" + new string(']', levels);
        Assert.True(SkillCatalog.ParseHeader(Nested(31)).Children.ContainsKey("metadata"));
        Assert.Throws<ArgumentException>(() => SkillCatalog.ParseHeader(Nested(32)));
        Assert.Throws<ArgumentException>(() => SkillCatalog.ParseHeader("description: " + new string('x', 16_384)));
    }

    [Fact]
    public void PackagedGuidesFollowPlatformMetadataAndSupportRelativeReferences()
    {
        var catalog = new SkillCatalog(Home);
        var entries = catalog.List();
        var expected = OperatingSystem.IsMacOS() ? 43 : OperatingSystem.IsWindows() ? 38 : 39;
        Assert.Equal(expected, entries.Count);
        Assert.All(entries, item => Assert.True(item.IsBundled));
        Assert.Contains("gateway", catalog.Read("hermes-agent", "references/webhooks.md"));
        Assert.NotEmpty(catalog.Read("hermes-agent", "templates/skin.yaml"));
        Assert.Throws<UnauthorizedAccessException>(() => catalog.Read("hermes-agent", "../codex/SKILL.md"));
        Assert.False(Directory.Exists(Home));
    }

    [Fact]
    public async Task BundledSkillsCanBeOverriddenLocallyAndRestored()
    {
        var tools = new WorkspaceTools(Home, null);
        var packaged = Assert.Single(tools.Skills.List(), s => s.Name == "systematic-debugging");
        Assert.True(packaged.IsBundled);
        var source = tools.Skills.Read(packaged.Name);
        Assert.Contains("Systematic Debugging", source);
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.Skills.DeleteAsync(packaged.Name, Token));
        var replacement = SkillCatalog.Template(packaged.Name, "Local debugging guide.", "Only the steps we use.");
        await tools.Skills.SaveAsync(packaged.Name, replacement, cancellationToken: Token);
        Assert.False(Assert.Single(tools.Skills.List(), s => s.Name == packaged.Name).IsBundled);
        Assert.Equal(replacement, tools.Skills.Read(packaged.Name));
        await tools.Skills.DeleteAsync(packaged.Name, Token);
        Assert.Equal(source, tools.Skills.Read(packaged.Name));
        Assert.Single(Directory.EnumerateFiles(Path.Join(Home, "trash"), "SKILL.md", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task SkillCreationAndSupportingFilesShareOneApprovalAndRemainScoped()
    {
        var calls = 0;
        var tools = new WorkspaceTools(Home, null, (request, _) =>
        {
            Assert.Contains("Review a project.", request.Details);
            Assert.Contains("references/checklist.md", request.Details);
            calls++;
            return Task.FromResult(true);
        });
        const string content = """
            ---
            name: review
            description: Review a project.
            metadata:
              hermes:
                tags: [review, testing]
                related_skills: [systematic-debugging]
            ---

            See references/checklist.md.
            """;
        var args = new
        {
            operations = new object[]
            {
                new { action = "create", name = "review", category = "testing", content },
                new { action = "write_file", name = "review", file_path = "references/checklist.md", file_content = "Run unit tests." }
            }
        };
        await Run(tools, "skill_manage", args);
        Assert.Equal(1, calls);
        var listed = await Run(tools, "skills_list", new { category = "testing" });
        Assert.Equal(1, listed.GetProperty("count").GetInt32());
        var view = await Run(tools, "skill_view", new { name = "testing/review" });
        Assert.Equal(content, view.GetProperty("content").GetString());
        Assert.Equal("testing", view.GetProperty("tags")[1].GetString());
        Assert.Equal("references/checklist.md", view.GetProperty("linked_files").GetProperty("references")[0].GetString());
        var linked = await Run(tools, "skill_view", new { name = "review", file_path = "references/checklist.md" });
        Assert.Equal("Run unit tests.", linked.GetProperty("content").GetString());
        Assert.True((await Call(tools, "skill_view", new { name = "review", file_path = "references/../../private.md" })).IsError);
        Assert.True((await Call(tools, "skill_view", new { name = "/tmp/review" })).IsError);
        Assert.True((await Call(tools, "skill_view", new { name = "review", file_path = "references/../SKILL.md" })).IsError);
    }

    [Fact]
    public async Task InvalidAndDeniedBatchesNeverPublishPartialSkills()
    {
        var tools = new WorkspaceTools(Home, null, Allow);
        var content = SkillCatalog.Template("example", "Local guide.", "Do the work.");
        var create = new { action = "create", name = "example", content };
        var invalid = new
        {
            operations = new object[]
            {
                create, new { action = "write_file", name = "example", file_path = "../sibling.md", file_content = "no" }
            }
        };
        Assert.True((await Call(tools, "skill_manage", invalid)).IsError);
        Assert.True((await Call(new WorkspaceTools(Home, null, Deny), "skill_manage", create)).IsError);
        Assert.DoesNotContain(tools.Skills.List(), s => s.Name == "example");
        await Run(tools, "skill_manage", create);
        await Run(tools, "skill_manage", new { action = "patch", name = "example", old_string = "the work", new_string = "the task" });
        Assert.Contains("Do the task.", tools.Skills.Read("example"));
        await Run(tools, "skill_manage", new { action = "delete", name = "example" });
        Assert.DoesNotContain(tools.Skills.List(), s => s.Name == "example");
    }

    [Fact]
    public async Task UnsupportedOrMalformedGuidesAreSkippedWithoutExecutingMarkdown()
    {
        var bad = Path.Join(Home, "skills", "bad");
        Directory.CreateDirectory(bad);
        File.WriteAllText(Path.Join(bad, "SKILL.md"), "---\nname: bad\ndescription: [not closed\n---\n\ncontent\n");
        var other = Path.Join(Home, "skills", "other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Join(other, "SKILL.md"), "---\nname: other\ndescription: Guide.\nplatforms: [unsupported]\n---\n\ncontent\n");
        var tools = new WorkspaceTools(Home, null, Allow);
        var content = SkillCatalog.Template("good", "Local guide.", "Literal text with a shell example.");
        await tools.Skills.SaveAsync("good", content, cancellationToken: Token);
        Assert.Equal("good", Assert.Single(tools.Skills.List(), s => !s.IsBundled).Name);
        Assert.Equal(content, tools.Skills.Read("good"));
        Assert.Contains("Local guide.", tools.BuildSystemPrompt());
    }

    [Fact]
    public async Task SessionTasksTrackRevisionAndMergeWithoutLeakingAcrossChats()
    {
        var tools = new WorkspaceTools(Home, null);
        var first = await Run(tools, "todo_list", new
        {
            todos = new[]
            {
                new { id = "b", content = "Later", status = "pending" },
                new { id = "a", content = "Now", status = "in_progress" }
            }
        });
        Assert.Equal("a", first.GetProperty("todos")[0].GetProperty("id").GetString());
        var update = new { todos = new[] { new { id = "a", status = "completed" } }, merge = true };
        var changed = await Run(tools, "todo_list", update);
        Assert.Equal(2, changed.GetProperty("revision").GetInt32());
        Assert.Equal(1, changed.GetProperty("summary").GetProperty("completed").GetInt32());
        var duplicate = await Run(tools, "todo_list", update);
        Assert.Equal(2, duplicate.GetProperty("revision").GetInt32());
        var invalid = await Call(tools, "todo_list", new { todos = new[] { new { id = "x" } } });
        Assert.True(invalid.IsError);
        Assert.Equal(2, (await Run(tools, "todo_list", new { })).GetProperty("todos").GetArrayLength());
        var second = await Run(new WorkspaceTools(Home, null), "todo_list", new { });
        Assert.Equal(0, second.GetProperty("todos").GetArrayLength());
    }
}
