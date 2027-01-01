using System.Text;
using Hermes.Tools;

namespace Hermes.SkillHub;

public sealed record HubSkill(string Identifier, string Name, string Category, string Description,
    IReadOnlyList<string> Tags, bool Installed, bool CanPreview, string? UnavailableReason);

/// <summary>One immutable review of a verified archive. Its package bytes are never fetched again on install.</summary>
public sealed class HubPreview
{
    internal object Owner { get; }
    internal VerifiedPackage Package { get; }
    private int _claimed;

    public HubSkill Skill { get; }
    public string Revision { get; }
    public string SourceUrl { get; }
    public string DestinationPath { get; }
    public string Overview { get; }
    public IReadOnlyList<SkillPackageFile> Files { get; }
    public int TotalBytes { get; }
    public bool ShadowsBundled { get; }

    internal HubPreview(object owner, HubSkill skill, string revision, VerifiedPackage package, SkillPackagePreview plan)
    {
        Owner = owner;
        Package = package;
        Skill = skill;
        Revision = revision;
        SourceUrl = $"https://github.com/{OfficialSkillHub.Repository}/tree/{revision}/{OfficialSkillHub.PathFor(skill.Identifier)}";
        DestinationPath = plan.DestinationPath;
        Files = plan.Files;
        TotalBytes = plan.TotalBytes;
        ShadowsBundled = plan.ShadowsBundled;
        var overview = new StringBuilder();
        overview.AppendLine(plan.Name).AppendLine(plan.Description.ReplaceLineEndings(" ")).AppendLine()
            .AppendLine("From " + SourceUrl).AppendLine("To " + DestinationPath)
            .AppendLine($"{Files.Count} {(Files.Count == 1 ? "file" : "files")}, {TotalBytes:N0} bytes");
        if (ShadowsBundled)
            overview.AppendLine("The profile copy will take precedence over a bundled skill.");
        var examples = Files.Where(file => file.IsReviewedExample).Select(file => file.RelativePath).ToArray();
        if (examples.Length > 0)
            overview.AppendLine($"The credential check flagged {string.Join(", ", examples)}. Inspect these files even though they match reviewed examples.");
        if (Files.Any(file => file.RelativePath.StartsWith("scripts/", StringComparison.Ordinal)))
            overview.AppendLine("Scripts are stored as plain text. The installer will not run them.");
        overview.AppendLine("Review all files. Installed instructions can affect future model actions.");
        Overview = overview.ToString().TrimEnd();
    }

    internal bool Claim() => Interlocked.Exchange(ref _claimed, 1) == 0;
}
