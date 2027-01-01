using System.Text.Json;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Application.Tests;

public sealed class DelegatedToolScopeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("hermes-delegated-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Home => Path.Join(_root.FullName, "profile");
    private string Workspace => _root.CreateSubdirectory("workspace").FullName;

    public void Dispose() => _root.Delete(recursive: true);

    [Theory]
    [InlineData(Toolset.None, "read_file,search_files,todo_list")]
    [InlineData(Toolset.Files, "todo_list")]
    [InlineData(Toolset.Planning, "read_file,search_files")]
    [InlineData(Toolset.Files | Toolset.Planning, "")]
    [InlineData(Toolset.All, "")]
    public void OperatorSettingsCapTheLiveWorkerTools(Toolset disabled, string expected)
    {
        using var worker = new WorkspaceTools(Home, Workspace, (_, _) => Task.FromResult(true), supportsVision: true);
        var settings = new Preferences { DisabledToolsets = disabled };
        var task = new DelegatedTask("Inspect", null);
        var tools = DelegatedTasks.ReadOnlyTools(settings, worker, task);
        Assert.Equal(expected, string.Join(',', tools.Select(d => d.Name).Order(StringComparer.Ordinal)));
        Assert.True(worker.Definitions.Count > tools.Length);
        using var noWorkspace = new WorkspaceTools(Home, null);
        Assert.Equal("todo_list", Assert.Single(DelegatedTasks.ReadOnlyTools(new(), noWorkspace, task)).Name);
    }

    [Fact]
    public void GlobalRestrictionsCanOnlyBeNarrowedByIndividualChildren()
    {
        using var worker = new WorkspaceTools(Home, Workspace);
        var tasks = DelegatedTasks.Parse(JsonElement.Parse("""
            {"tools":["read_file","todo_list"],"tasks":[
              {"goal":"Both"},{"goal":"Read","tools":["read_file"]},{"goal":"Reason","tools":[]}
            ]}
            """), 3);
        Assert.Equal(["read_file", "todo_list"], tasks[0].Tools);
        Assert.Equal(["read_file", "todo_list"], DelegatedTasks.ReadOnlyTools(new(), worker, tasks[0])
            .Select(tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.Equal("read_file", Assert.Single(DelegatedTasks.ReadOnlyTools(new(), worker, tasks[1])).Name);
        Assert.Empty(DelegatedTasks.ReadOnlyTools(new(), worker, tasks[2]));
        Assert.Empty(DelegatedTasks.ReadOnlyTools(new() { DisabledToolsets = Toolset.Files }, worker, tasks[1]));
        Assert.Empty(DelegatedTasks.ReadOnlyTools(new(), worker, new DelegatedTask("Injected", null, ["terminal", "skill_view"])));
    }

    [Fact]
    public async Task DispatchRejectsDisabledToolsEvenWithAForgedDefinitionList()
    {
        using var worker = new WorkspaceTools(Home, Workspace, (_, _) => throw new Xunit.Sdk.XunitException("Unexpected approval"),
            supportsVision: true);
        string[] blocked =
        [
            "write_file", "patch", "terminal", "process_manage", "execute_code", "vision_analyze", "skills_list",
            "skill_view", "memory", "session_search", "delegate_task", "kanban_list", "mcp__test__read", "tool_call",
            "web_search", "cronjob_manage", "READ_FILE", "read_file "
        ];
        foreach (var name in blocked)
        {
            ToolDefinition[] forged = [new(name, "Not authorized", "{}")];
            var result = await DelegatedTasks.ExecuteAsync(worker, forged, new("id", name, "{}"), Token);
            Assert.True(result.IsError);
            Assert.Contains("read-only", result.Content);
        }
        var allowed = DelegatedTasks.ReadOnlyTools(new(), worker, new("No files", null, ["todo_list"]));
        var read = await DelegatedTasks.ExecuteAsync(worker, allowed, new("id", "read_file", """{"path":"."}"""), Token);
        Assert.True(read.IsError);
        Assert.Contains("read-only", read.Content);
        Assert.False(Directory.Exists(Home));
        Assert.Empty(Directory.GetFiles(Workspace));
    }

    [Fact]
    public async Task ChildReadsAndSearchesHonorProfileBoundariesAndRedactEscapedSecrets()
    {
        const string key = "test+\"<secret>&fixture";
        File.WriteAllText(Path.Join(Workspace, "note.md"), $"marker {key}");
        File.WriteAllText(Path.Join(Workspace, ".env"), "private");
        Directory.CreateDirectory(Home);
        File.WriteAllText(Path.Join(Home, "memory.md"), "private");
        using var worker = new WorkspaceTools(Home, Workspace);
        var tools = DelegatedTasks.ReadOnlyTools(new(), worker, new("Check", null));
        async Task<ToolResult> Call(string name, object args) =>
            await DelegatedTasks.ExecuteAsync(worker, tools, new("id", name, JsonSerializer.Serialize(args)), Token, [key]);

        var read = await Call("read_file", new { path = "note.md" });
        Assert.False(read.IsError, read.Content);
        Assert.Equal("1|marker ***\n", JsonElement.Parse(read.Content).GetProperty("content").GetString());
        var search = await Call("search_files", new { pattern = "marker" });
        Assert.False(search.IsError, search.Content);
        var hit = Assert.Single(JsonElement.Parse(search.Content).GetProperty("matches").EnumerateArray());
        Assert.Contains("marker ***", hit.GetProperty("content").GetString());
        foreach (var path in new[] { ".env", Path.Join(Home, "memory.md"), "../profile/memory.md" })
        {
            var denied = await Call("read_file", new { path });
            Assert.True(denied.IsError);
            Assert.DoesNotContain("private", denied.Content);
        }
        Assert.Equal($"marker {key}", File.ReadAllText(Path.Join(Workspace, "note.md")));
    }

    [Fact]
    public async Task ChildPlanningUsesItsOwnEphemeralListWithoutAccessToTheParentOrSibling()
    {
        using var child = new WorkspaceTools(Home, null);
        using var other = new WorkspaceTools(Home, null);
        var tools = DelegatedTasks.ReadOnlyTools(new(), child, new("Plan", null));
        var update = new ToolCall("plan", "todo_list", """{"todos":[{"id":"a","content":"Child only","status":"pending"}]}""");
        var result = await DelegatedTasks.ExecuteAsync(child, tools, update, Token);
        Assert.False(result.IsError, result.Content);
        Assert.Equal("Child only", Assert.Single(child.Activity().Plan).Content);
        Assert.Empty(other.Activity().Plan);
        Assert.False(Directory.Exists(Home));
    }
}
