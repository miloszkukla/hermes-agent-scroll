namespace Hermes.Tools;

/// <summary>A profile-local command. FileName is a leaf name, never an absolute path.</summary>
public sealed record SkillBundleInfo(string Name, string Slug, string Description, string Instruction,
    IReadOnlyList<string> Skills, string FileName);

public sealed record SkillBundleReload(IReadOnlyList<SkillBundleInfo> Added, IReadOnlyList<SkillBundleInfo> Removed,
    IReadOnlyList<string> Unchanged, int Total);

internal sealed record BundleSource(string Identity, string Digest, string Text);
internal sealed record BundleDefinition(SkillBundleInfo Info, BundleSource Source);
internal sealed record BundleGuide(SkillInfo Skill, string Identity, string Digest);

/// <summary>One reviewed change, bound to its originating catalog and exact file contents.</summary>
public sealed class SkillBundleEdit
{
    internal SkillBundleEdit(SkillBundleCatalog owner, BundleDefinition? original, SkillBundleInfo? after,
        string? yaml, string identity, int missingParents)
    {
        Owner = owner;
        Original = original;
        After = after;
        AfterYaml = yaml;
        Identity = identity;
        MissingParents = missingParents;
    }

    internal SkillBundleCatalog Owner { get; }
    internal BundleDefinition? Original { get; }
    internal string Identity { get; }
    internal int MissingParents { get; }
    internal int Applied;
    public SkillBundleInfo? Before => Original?.Info;
    public SkillBundleInfo? After { get; }
    public string FileName => (Before ?? After!).FileName;
    public string? BeforeYaml => Original?.Source.Text;
    public string? AfterYaml { get; }
}

/// <summary>Review the complete literal Prompt, including any skipped skills, before authorizing a private turn.</summary>
public sealed class SkillBundleInvocation
{
    internal SkillBundleInvocation(SkillBundleCatalog owner, BundleDefinition definition, string userInstruction,
        string prompt, BundleGuide[] guides, string[] missing, string[] disabled)
    {
        Owner = owner;
        Definition = definition;
        UserInstruction = userInstruction;
        Prompt = prompt;
        Guides = guides;
        Loaded = Array.AsReadOnly(guides.Select(g => g.Skill.Name).ToArray());
        Missing = Array.AsReadOnly(missing);
        Disabled = Array.AsReadOnly(disabled);
    }

    internal SkillBundleCatalog Owner { get; }
    internal BundleDefinition Definition { get; }
    internal string UserInstruction { get; }
    internal BundleGuide[] Guides { get; }
    internal int Checked;
    internal int Recorded;
    public SkillBundleInfo Bundle => Definition.Info;
    public string Prompt { get; }
    public IReadOnlyList<string> Loaded { get; }
    public IReadOnlyList<string> Missing { get; }
    public IReadOnlyList<string> Disabled { get; }
}
