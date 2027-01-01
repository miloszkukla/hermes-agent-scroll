using System.Text.Json;

namespace Hermes.Starmap.Tests;

public sealed partial class LearningGraphTests
{
    [Fact]
    public void TheMostRecentSkillsFitTheRemainingBudgetAndEdgesAlwaysHaveBothEndpoints()
    {
        var guides = Enumerable.Range(0, LearningGraph.MaxNodes + 12).Select(i => $"item-{i:d3}").ToArray();
        foreach (var guide in guides) Skill(guide, header: "related_skills: [item-000, item-523]\n");
        Usage(guides.Select((name, index) => (name, index)).ToDictionary(g => g.name, g => new
        {
            use_count = 1, last_used_at = When + g.index
        }));
        var skillsOnly = Build();
        Assert.Equal(LearningGraph.MaxNodes, skillsOnly.Nodes.Count);
        Assert.True(skillsOnly.Stats.Truncated);
        Assert.Equal("item-523", skillsOnly.Nodes[0].Id);
        Assert.Equal("item-012", skillsOnly.Nodes[^1].Id);
        Memory(string.Join("\n§\n", Enumerable.Range(0, 130).Select(i => $"Item {i}")));
        Memory(string.Join("\n§\n", Enumerable.Range(0, 130).Select(i => $"Personal {i}")), true);
        var all = Build(true);
        var ids = all.Nodes.Select(n => n.Id).ToHashSet();
        Assert.Equal(LearningGraph.MaxNodes, ids.Count);
        Assert.Equal(LearningGraph.MaxMemoryCards, all.Memory.Count);
        Assert.Equal(LearningGraph.MaxMemoryCards / 2, all.Memory.Count(c => c.Source == "profile"));
        Assert.Equal(LearningGraph.MaxNodes - LearningGraph.MaxMemoryCards, all.Stats.LearnedSkills);
        Assert.All(all.Edges, edge =>
        {
            Assert.Contains(edge.Source, ids);
            Assert.Contains(edge.Target, ids);
        });
    }

    [Fact]
    public void DenseSkillEdgesRemainBoundedWithoutDroppingMemoryLinks()
    {
        var guides = Enumerable.Range(0, 75).Select(i => $"alpha-{i:d2}").ToArray();
        var header = "related_skills: [" + string.Join(", ", guides) + "]\n";
        foreach (var guide in guides) Skill(guide, header: header);
        Usage(guides.ToDictionary(name => name, _ => new { use_count = 1 }));
        Memory("alpha-00");
        var graph = Build(true);
        Assert.Equal(LearningGraph.MaxEdges, graph.Edges.Count);
        Assert.Equal(graph.Edges.Count, graph.Edges.Distinct().Count());
        Assert.Equal(4, graph.Stats.MemorySkillEdges);
        Assert.Equal(LearningGraph.MaxEdges - 4, graph.Stats.RelatedEdges);
        Assert.True(graph.Stats.Truncated);
        Assert.Equal(JsonSerializer.Serialize(graph), JsonSerializer.Serialize(Build(true)));
    }

    [Fact]
    public void OversizedLedgerAndMemoryAreSkippedWithoutReadsBeyondTheLimits()
    {
        Write(Ledger, new string('x', 2 * 1024 * 1024 + 1));
        Memory(new string('m', 256 * 1024 + 1));
        Memory("Small profile note", user: true);
        var graph = Build(true);
        Assert.Equal("Small profile note", Assert.Single(graph.Nodes).Label);
        Assert.True(graph.Stats.Truncated);
    }

    [Fact]
    public void PreCancelledBuildNeverOpensTheProfile()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => LearningGraph.Build(Home, true, cancellationToken: stop.Token));
        Assert.False(Directory.Exists(Home));
    }

    [Fact]
    public void NonscalarCountersAndUnreasonableDatesCannotBreakRendering()
    {
        Skill("release");
        Skill("task");
        Write(Ledger, """
            {
              "release": {"use_count":99999999999,"created_at":1e300,"pinned":"true"},
              "task": {"use_count":[],"created_by":"learn","state":{"bad":1}}
            }
            """);
        var graph = Build();
        var release = Assert.Single(graph.Nodes, n => n.Id == "release");
        Assert.Equal(int.MaxValue, release.UseCount);
        Assert.Equal("file_modified", release.DateSource);
        Assert.False(release.Pinned);
        var task = Assert.Single(graph.Nodes, n => n.Id == "task");
        Assert.Equal(0, task.UseCount);
        Assert.Equal("active", task.State);
    }
}
