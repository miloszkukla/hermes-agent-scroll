using System.Text;
using System.Text.Json;

namespace Hermes.Starmap.Tests;

public sealed partial class LearningGraphTests
{
    [Fact]
    public void TheDefaultProjectionDoesNotReadOrDiscloseMemoryOrAnyConversation()
    {
        Skill("release");
        Usage(new { release = new { created_by = "agent", notes = "ledger-private" } });
        Memory("Release notes are private.");
        Memory("Private profile note", user: true);
        Write(Path.Join(Home, "sessions", "private.json"), "conversation-private");
        var graph = Build();
        Assert.Equal("release", Assert.Single(graph.Nodes).Id);
        Assert.Empty(graph.Memory);
        Assert.Empty(graph.Edges);
        Assert.Equal(0, graph.Stats.MemoryNodes);
        Assert.Equal(0, graph.Stats.MemorySkillEdges);
        var text = JsonSerializer.Serialize(graph);
        Assert.DoesNotContain("private", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Home, text);
        Assert.DoesNotContain("conversation", text);
        var enabled = JsonSerializer.Serialize(Build(true));
        Assert.DoesNotContain("ledger-private", enabled);
        Assert.DoesNotContain("conversation-private", enabled);
        Assert.DoesNotContain("Private skill", enabled);
    }

    [Fact]
    public void CardsUseNativeSectionParsingStableFingerprintsAndActualFileDates()
    {
        var path = Memory("\ufeff  alpha  \r\n§\r\n# Title\r\nBody");
        Memory("Preferences", user: true);
        var graph = Build(true);
        var cards = graph.Memory;
        Assert.Equal(new[] { "alpha", "Title", "Preferences" }, cards.Select(c => c.Title));
        Assert.Equal("memory:memory:0:8ed3f6ad685b", cards[0].Id);
        Assert.Equal("# Title\nBody", cards[1].Body);
        Assert.StartsWith("memory:profile:2:", cards[2].Id);
        Assert.Equal(3, graph.Stats.MemoryNodes);
        Assert.Equal(0, graph.Stats.LearnedSkills);
        Assert.Equal(0, graph.Stats.IsolatedPct);
        Assert.Equal(new StarmapCluster("memory", 3), Assert.Single(graph.Clusters));
        Assert.Equal(cards.Select(c => c.Id), graph.Nodes.Select(n => n.Id));
        Assert.All(graph.Nodes, node =>
        {
            Assert.Equal("memory", node.Kind);
            Assert.Equal(When, node.Timestamp);
            Assert.Equal("file_modified", node.DateSource);
            Assert.Equal(node.Source, node.MemorySource);
        });
        Write(path, "# Title\nBody");
        var moved = Build(true).Memory[0];
        Assert.Equal(cards[1].Fingerprint, moved.Fingerprint);
        Assert.NotEqual(cards[1].Id, moved.Id);
    }

    [Fact]
    public void RedactsBeforeTitlesLinksAndDigestsAndNeverReturnsRawProfilePaths()
    {
        Skill("sensitive");
        Skill("public", header: "category: sensitive\n");
        Usage(new
        {
            sensitive = new { use_count = 1 },
            @public = new { use_count = 3, state = "private-internal-state", created_by = "private-name" }
        });
        var memory = Memory("sensitive public\npassword=opaqueCredential\n\u202Etrick");
        var graph = Build(true, ["sensitive"]);
        var card = Assert.Single(graph.Memory);
        Assert.Equal("*** public", card.Title);
        Assert.Contains("password=***", card.Body);
        Assert.DoesNotContain('\u202E', card.Body);
        Assert.Equal("public", Assert.Single(graph.Edges).Target);
        var node = Assert.Single(graph.Nodes, n => n.Kind == "skill");
        Assert.Equal("general", node.Category);
        Assert.Null(node.CreatedBy);
        Assert.Equal("active", node.State);
        var output = JsonSerializer.Serialize(graph);
        foreach (var forbidden in new[] { "sensitive", "opaqueCredential", "private-name", "private-internal-state", Home })
            Assert.DoesNotContain(forbidden, output);
        Write(memory, "sensitive public\npassword=otherCredential\n\u202Etrick");
        Assert.Equal(card.Fingerprint, Assert.Single(Build(true, ["sensitive"]).Memory).Fingerprint);
    }

    [Fact]
    public void FingerprintsUseTheWholeRedactedEntryAndClippingPreservesUnicodeScalars()
    {
        var prefix = new string('x', 79) + "🔬" + new string('y', 1119) + "🔬";
        var path = Memory(prefix + "tail-a");
        var first = Build(true);
        var card = Assert.Single(first.Memory);
        Assert.Equal(new string('x', 79) + "🔬…", card.Title);
        Assert.Equal(prefix, card.Body);
        Assert.True(first.Stats.Truncated);
        Write(path, prefix + "tail-b");
        var second = Assert.Single(Build(true).Memory);
        Assert.Equal(card.Body, second.Body);
        Assert.NotEqual(card.Fingerprint, second.Fingerprint);
    }

    [Fact]
    public void MemoryEdgesPreferFullNamesAndThenTokenOverlapWithFourTargetsPerCard()
    {
        string[] names = ["work-notes", "work-admin", "work-mail", "work-files", "work-tests", "reporting"];
        foreach (var name in names) Skill(name);
        Usage(names.ToDictionary(name => name, _ => new { use_count = 3 }));
        Memory("WORK-NOTES and work tests");
        var graph = Build(true);
        var source = Assert.Single(graph.Memory).Id;
        Assert.Equal(new[] { "work-notes", "work-tests", "work-admin", "work-files" }, graph.Edges.Select(e => e.Target));
        Assert.All(graph.Edges, edge => Assert.Equal(source, edge.Source));
        Assert.Equal(4, graph.Stats.MemorySkillEdges);
        Assert.Equal(100, graph.Stats.IsolatedPct);
    }

    [Fact]
    public void GraphReadsOnlyTheSelectedProfile()
    {
        var other = Path.Join(_root.FullName, "other");
        Write(Path.Join(other, "skills", "release", "SKILL.md"), "---\nname: release\ndescription: Other\n---\nBody.");
        Write(Path.Join(other, "skills", ".usage.json"), """{"release":{"use_count":999}}""");
        Write(Path.Join(other, "memories", "MEMORY.md"), "Other private profile");
        Skill("release");
        Usage(new { release = new { use_count = 1 } });
        Memory("Local");
        var graph = Build(true);
        Assert.Equal("Local", Assert.Single(graph.Memory).Title);
        Assert.Equal(1, Assert.Single(graph.Nodes, n => n.Kind == "skill").UseCount);
        Assert.DoesNotContain("Other", JsonSerializer.Serialize(graph));
    }

    [Fact]
    public void SymlinkedMemoryFilesAreNotFollowedAndOptOutDoesNotProbeThem()
    {
        if (OperatingSystem.IsWindows()) return;
        var outside = Write(Path.Join(_root.FullName, "outside.md"), "External private note");
        Directory.CreateDirectory(Path.Join(Home, "memories"));
        File.CreateSymbolicLink(Path.Join(Home, "memories", "MEMORY.md"), outside);
        Memory("Valid preference", true);
        Assert.False(Build().Stats.Truncated);
        var graph = Build(true);
        Assert.Equal("Valid preference", Assert.Single(graph.Memory).Title);
        Assert.True(graph.Stats.Truncated);
        Assert.DoesNotContain("External", JsonSerializer.Serialize(graph));
    }

    [Fact]
    public void LinkedSkillFoldersAndProfileRootsAreExcluded()
    {
        if (OperatingSystem.IsWindows()) return;
        var external = Path.Join(_root.FullName, "outside");
        Write(Path.Join(external, "SKILL.md"), "---\nname: external\ndescription: Test\n---\nBody.");
        Skill("valid");
        Usage(new { external = new { use_count = 1 }, valid = new { use_count = 3 } });
        Directory.CreateSymbolicLink(Path.Join(Home, "skills", "external"), external);
        Assert.Equal("valid", Assert.Single(Build().Nodes).Id);
        var link = Directory.CreateSymbolicLink(Path.Join(_root.FullName, "linked"), Home);
        var graph = LearningGraph.Build(link.FullName, true, cancellationToken: Token);
        Assert.Empty(graph.Nodes);
        Assert.True(graph.Stats.Truncated);
    }

    [Theory]
    [InlineData("bad")]
    [InlineData("{}{}")]
    [InlineData("[]")]
    [InlineData("""{"same":{},"same":{}}""")]
    public void InvalidUsageMetadataDoesNotHideValidOptedInMemory(string body)
    {
        Write(Ledger, body);
        Memory("Still available");
        var graph = Build(true);
        Assert.Equal("Still available", Assert.Single(graph.Memory).Title);
        Assert.True(graph.Stats.Truncated);
        Assert.Equal(body, File.ReadAllText(Ledger));
    }

    [Fact]
    public void ProfileWithoutUsageCannotFallBackToFilesOrEventsOutsideItsRoot()
    {
        Skill("local");
        Write(Path.Join(Home, "state.db"), "irrelevant");
        Write(Path.Join(_root.FullName, "skills", ".usage.json"), """{"local":{"created_by":"agent"}}""");
        Assert.Empty(Build().Nodes);
        Assert.False(File.Exists(Ledger));
    }
}
