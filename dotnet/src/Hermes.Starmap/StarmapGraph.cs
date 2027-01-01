namespace Hermes.Starmap;

/// <summary>Profile-local journey. Timestamps are UTC Unix seconds. IDs never contain filesystem paths.</summary>
public sealed record StarmapGraph(IReadOnlyList<StarmapNode> Nodes, IReadOnlyList<StarmapEdge> Edges,
    IReadOnlyList<StarmapCluster> Clusters, IReadOnlyList<StarmapMemoryCard> Memory, StarmapStats Stats);

public sealed record StarmapNode(string Id, string Label, string Kind, string Category, long? Timestamp,
    int UseCount, string State, string? CreatedBy, bool Pinned, string? MemorySource, string DateSource,
    string Source = "profile");

public sealed record StarmapEdge(string Source, string Target);

public sealed record StarmapCluster(string Category, int Count);

public sealed record StarmapMemoryCard(string Id, string Source, long? Timestamp, string Title, string Body,
    string Fingerprint);

/// <summary>Density, linked nodes, categories and isolated percentage describe only the skill subgraph.</summary>
public sealed record StarmapStats(int LearnedSkills, int RelatedEdges, int MemoryNodes, int MemorySkillEdges,
    int Used, int AgentCreated, int Categories, int LinkedNodes, bool Truncated, double EdgesPerNode, double IsolatedPct)
{
    public int Nodes => LearnedSkills;
    public IReadOnlyList<StarmapCluster> TopCategories { get; init; } = [];
}
