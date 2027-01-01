using System.Security.Cryptography;
using System.Text.Json;
using Hermes.Tools;

namespace Hermes.SkillHub;

/// <summary>File identities retained across download, native validation, user review and installation.</summary>
internal sealed class VerifiedPackage
{
    // A warning for a synthetic example is waived only in the exact package that was reviewed.
    private sealed record Review(Dictionary<string, string> Files, string[] Examples);

    private static readonly Lazy<Dictionary<string, Review>> Reviews = new(() =>
    {
        using var stream = typeof(VerifiedPackage).Assembly.GetManifestResourceStream("Hermes.SkillHub.ReviewedExamples.json")
            ?? throw new InvalidDataException("The reviewed examples manifest is missing.");
        return JsonSerializer.Deserialize<Dictionary<string, Review>>(stream, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("The reviewed examples manifest is invalid.");
    });

    internal byte[] Archive { get; }
    private readonly Dictionary<string, string> _files;
    private readonly string _name;
    private readonly string[] _examples = [];

    internal VerifiedPackage(HubSkill skill, byte[] archive, Dictionary<string, string> hashes)
    {
        Archive = archive;
        _name = skill.Name;
        _files = hashes;
        if (Reviews.Value.TryGetValue(skill.Identifier, out var review) && review.Files.Count == hashes.Count &&
            hashes.All(item => review.Files.TryGetValue(item.Key, out var expected) && expected == item.Value))
            _examples = review.Examples;
    }

    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private bool Matches(SkillPackageFile file) => _files.TryGetValue(file.RelativePath, out var expected) &&
        expected == Hash(file.Encode());

    internal bool ReviewedExample(string name, SkillPackageFile file) =>
        name == _name && _examples.Contains(file.RelativePath, StringComparer.Ordinal) && Matches(file);

    internal bool Matches(SkillPackagePreview plan) =>
        plan.Name == _name && plan.Files.Count == _files.Count && plan.Files.All(Matches);
}
