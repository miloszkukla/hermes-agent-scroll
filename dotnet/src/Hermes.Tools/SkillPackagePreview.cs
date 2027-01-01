using System.Text;

namespace Hermes.Tools;

/// <summary>Plain text for operator review. Original UTF-8 bytes and line endings are preserved on transfer.</summary>
public sealed record SkillPackageFile(string RelativePath, int ByteCount, string Content)
{
    internal bool HasBom { get; init; }
    internal bool IsReviewedExample { get; init; }

    internal byte[] Encode()
    {
        var bytes = Encoding.UTF8.GetBytes(Content);
        return HasBom ? [.. Encoding.UTF8.Preamble, .. bytes] : bytes;
    }
}

/// <summary>An immutable, profile-specific transfer plan. Only a successful preview can authorize an apply.</summary>
public sealed class SkillPackagePreview
{
    internal string ProfileRoot { get; }
    internal Func<string, SkillPackageFile, bool>? ReviewedExample { get; }
    public string Name { get; }
    public string Description { get; }
    public string? Category { get; }
    public string SourcePath { get; }
    public string DestinationPath { get; }
    public bool IsExport { get; }
    public bool ShadowsBundled { get; }
    public IReadOnlyList<SkillPackageFile> Files { get; }
    public int TotalBytes { get; }
    public string Overview { get; }
    public string Summary { get; }

    internal SkillPackagePreview(string profileRoot, SkillInfo info, string source, string destination,
        bool export, bool shadowsBundled, SkillPackageFile[] files, Func<string, SkillPackageFile, bool>? reviewedExample = null)
    {
        ProfileRoot = profileRoot;
        ReviewedExample = reviewedExample;
        Name = info.Name;
        Description = info.Description;
        Category = info.Category;
        SourcePath = source;
        DestinationPath = destination;
        IsExport = export;
        ShadowsBundled = shadowsBundled;
        Files = Array.AsReadOnly(files);
        TotalBytes = files.Sum(file => file.ByteCount);
        var summary = new StringBuilder();
        summary.Append(export ? "Export " : "Import ");
        if (Category != null) summary.Append(Category).Append('/');
        summary.AppendLine(Name).AppendLine(Description.ReplaceLineEndings(" ")).AppendLine();
        summary.AppendLine("From " + source).AppendLine("To " + destination);
        if (shadowsBundled)
            summary.AppendLine("The local copy will take precedence over a bundled skill.");
        if (!export)
            summary.AppendLine("Review all instructions before installing. Skills can influence future model actions.");
        if (files.Any(file => file.IsReviewedExample))
            summary.AppendLine("This official package contains credential examples matching reviewed public files. Inspect them before installing.");
        if (files.Any(file => file.RelativePath.StartsWith("scripts/", StringComparison.Ordinal)))
            summary.AppendLine("This package includes scripts. They are transferred as plain text and never run during transfer.");
        summary.AppendLine().AppendLine($"{files.Length} {(files.Length == 1 ? "file" : "files")}, {TotalBytes:N0} bytes");
        Overview = summary.ToString().TrimEnd();
        foreach (var file in files)
            summary.AppendLine($"{file.RelativePath}  ({file.ByteCount:N0} bytes)");
        Summary = summary.ToString().TrimEnd();
    }
}
