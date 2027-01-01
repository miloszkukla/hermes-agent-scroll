using System.Text;
using System.Text.Json;
using Hermes.Tools;

namespace Hermes.Starmap.Tests;

public sealed partial class LearningGraphTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("hermes-starmap-tests-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Home => Path.Join(_root.FullName, "selected");
    private string Ledger => Path.Join(Home, "skills", ".usage.json");
    private const long When = 1700000000;
    private const string Bundled = "systematic-debugging";

    public void Dispose() => _root.Delete(true);

    private static string Write(string path, string body, long when = When)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, body);
        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeSeconds(when).UtcDateTime);
        return path;
    }

    private string Skill(string name, string? folder = null, string header = "", long when = When) =>
        Write(Path.Join(Home, "skills", folder, name, "SKILL.md"),
            $"---\nname: {name}\ndescription: Private skill description.\n{header}---\nPrivate skill body.", when);

    private void Usage(object usage) => Write(Ledger, JsonSerializer.Serialize(usage));
    private string Memory(string body, bool user = false) =>
        Write(Path.Join(Home, "memories", user ? "USER.md" : "MEMORY.md"), body);

    private StarmapGraph Build(bool memory = false, IEnumerable<string>? secrets = null) =>
        LearningGraph.Build(Home, memory, secrets, Token);

    [Fact]
    public void NewProfileRemainsEmptyAndNoFilesystemEntriesAreCreated()
    {
        var graph = Build(true);
        Assert.Empty(graph.Nodes);
        Assert.Empty(graph.Edges);
        Assert.Empty(graph.Memory);
        Assert.Empty(graph.Clusters);
        Assert.Equal(0, graph.Stats.IsolatedPct);
        Assert.Equal(0, graph.Stats.EdgesPerNode);
        Assert.False(graph.Stats.Truncated);
        Assert.Empty(_root.EnumerateFileSystemInfos());
    }

    [Fact]
    public void ReadsOnlySignalsForPresentSkillsAndRecognizesCustomCategories()
    {
        Skill("authored", "code", "category: developer\n");
        Skill("taught", header: "metadata:\n  hermes:\n    category: Custom Topics\n");
        Skill("used", "work");
        foreach (var name in new[] { "local", "seen", "imported", "external", "retired", "absent" })
            Skill(name);
        Usage(new
        {
            authored = new { created_by = "agent", pinned = true },
            taught = new { created_by = "learn" },
            used = new { use_count = "5", state = "stale" },
            local = new { created_by = "user" },
            seen = new { view_count = 3, patch_count = 5 },
            imported = new { created_by = "hub", pinned = true },
            external = new { source = "external", use_count = 6 },
            retired = new { state = "archived", use_count = 9 },
            missing = new { use_count = 10 }
        });
        var graph = Build();
        Assert.Equal(new[] { "authored", "taught", "used" }, graph.Nodes.Select(n => n.Id));
        var agent = graph.Nodes[0];
        Assert.Equal("agent", agent.CreatedBy);
        Assert.True(agent.Pinned);
        Assert.Equal("developer", agent.Category);
        Assert.Equal("Custom Topics", graph.Nodes[1].Category);
        Assert.Equal("work", graph.Nodes[2].Category);
        Assert.Equal(5, graph.Nodes[2].UseCount);
        Assert.Equal("stale", graph.Nodes[2].State);
        Assert.All(graph.Nodes, node =>
        {
            Assert.Equal("skill", node.Kind);
            Assert.Equal("profile", node.Source);
            Assert.Equal(When, node.Timestamp);
            Assert.Equal("file_modified", node.DateSource);
            Assert.Null(node.MemorySource);
        });
        Assert.Equal(1, graph.Stats.AgentCreated);
        Assert.Equal(1, graph.Stats.Used);
        Assert.Equal(3, graph.Stats.LearnedSkills);
        Assert.Equal(3, graph.Stats.Categories);
    }

    [Fact]
    public void BundledSkillsOnlyAppearWithActualUseAndCurrentSource()
    {
        Usage(new Dictionary<string, object> { [Bundled] = new { created_by = "agent", use_count = 0 } });
        Assert.Empty(Build().Nodes);
        Usage(new Dictionary<string, object> { [Bundled] = new { source = "profile", use_count = 2 } });
        Assert.Empty(Build().Nodes);
        Usage(new Dictionary<string, object> { [Bundled] = new { source = "bundled", use_count = 2 } });
        var bundled = Assert.Single(Build().Nodes);
        Assert.Equal("bundled", bundled.Source);
        Assert.Equal(2, bundled.UseCount);
        Assert.Equal("unknown", bundled.DateSource);
        Assert.Null(bundled.Timestamp);
        Skill(Bundled);
        Assert.Empty(Build().Nodes);
    }

    [Fact]
    public async Task NativeOperatorActivationChangesTheMapButPreviewDoesNot()
    {
        Skill("untouched");
        var catalog = new SkillCatalog(Home);
        catalog.Read("untouched");
        Assert.Empty(Build().Nodes);
        await catalog.ReadForUseAsync("untouched", Token);
        await catalog.ReadForUseAsync(Bundled, Token);
        var graph = Build();
        Assert.Equal(2, graph.Stats.Used);
        Assert.All(graph.Nodes, node =>
        {
            Assert.Equal(1, node.UseCount);
            Assert.Equal("last_activity_at", node.DateSource);
            Assert.NotNull(node.Timestamp);
        });
    }

    [Theory]
    [InlineData("""{"last_used_at":1700000001.99}""", 1700000001L, "last_used_at")]
    [InlineData("""{"last_used_at":"1700000001.9","created_at":100}""", 1700000001L, "last_used_at")]
    [InlineData("""{"last_activity_at":"2020-01-01T04:30:00+04:30"}""", 1577836800L, "last_activity_at")]
    [InlineData("""{"last_used_at":null,"last_viewed_at":"2020-01-01T00:00:00"}""", 1577836800L, "last_viewed_at")]
    [InlineData("""{"last_used_at":{},"last_patched_at":"2020-01-01"}""", 1577836800L, "last_patched_at")]
    [InlineData("""{"last_used_at":"not a date","created_at":100}""", 100L, "created_at")]
    [InlineData("""{"last_used_at":253402300800}""", When, "file_modified")]
    [InlineData("""{"last_used_at":"NaN"}""", When, "file_modified")]
    public void ActivityDatesHaveStablePrecedenceAndUtcSemantics(string properties, long timestamp, string source)
    {
        Skill("clock");
        Write(Ledger, "{\"clock\":{\"use_count\":1," + properties[1..] + "}");
        var row = Assert.Single(Build().Nodes);
        Assert.Equal(timestamp, row.Timestamp);
        Assert.Equal(source, row.DateSource);
    }

    [Fact]
    public void RelatedEdgesAreUndirectedUniqueAndNeverMentionUnchartedNames()
    {
        Skill("alpha", "code", "related_skills: [bravo, charlie, missing, alpha, bravo]\n");
        Skill("bravo", "code", "metadata:\n  hermes:\n    related_skills: alpha, charlie\n");
        Skill("charlie", "code");
        Skill("delta", "build");
        Usage(new
        {
            alpha = new { created_by = "learn" }, bravo = new { created_by = "agent" },
            charlie = new { use_count = 2 }, delta = new { use_count = 1 }
        });
        Memory("delta");
        var graph = Build(true);
        Assert.Equal(new[]
        {
            new StarmapEdge("alpha", "bravo"), new StarmapEdge("alpha", "charlie"),
            new StarmapEdge("bravo", "charlie"), new StarmapEdge(graph.Memory[0].Id, "delta")
        }, graph.Edges);
        Assert.Equal(3, graph.Stats.RelatedEdges);
        Assert.Equal(1, graph.Stats.MemorySkillEdges);
        Assert.Equal(3, graph.Stats.LinkedNodes);
        Assert.Equal(25, graph.Stats.IsolatedPct);
        Assert.Equal(0.75, graph.Stats.EdgesPerNode);
        Assert.Equal(2, graph.Stats.Categories);
        Assert.Equal(3, graph.Clusters.Count);
        Assert.Equal(new StarmapCluster("code", 3), graph.Clusters[0]);
        Assert.Equal(new StarmapCluster("code", 3), graph.Stats.TopCategories[0]);
    }
}
