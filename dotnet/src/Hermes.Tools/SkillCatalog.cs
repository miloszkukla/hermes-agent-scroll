using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hermes.Context;
using Hermes.Core;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Hermes.Tools;

public sealed record SkillInfo(string Name, string Description, string? Category, string Path)
{
    public bool IsBundled { get; init; }
    internal string? DeclaredCategory { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public IReadOnlyList<string> RelatedSkills { get; init; } = [];
}

/// <summary>Profile skills override the packaged guides. Listing and reading skills never run code.</summary>
public sealed partial class SkillCatalog
{
    private const int MaxFileBytes = 256 * 1024;
    private const string MainFile = "SKILL.md";
    private static readonly string[] ResourceFolders = ["references", "scripts", "templates", "assets"];
    private static readonly FileAccessPolicy Package = new(Path.Combine(AppContext.BaseDirectory, "BundledSkills"));
    private static readonly Lazy<SkillInfo[]> Bundled = new(() => Discover(Package, Package.Root, true).ToArray());
    private readonly FileAccessPolicy _profile;

    public SkillCatalog(string profileHome)
    {
        _profile = new FileAccessPolicy(profileHome);
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Slug();

    private static string ValidateName(string name)
    {
        if (!Slug().IsMatch(name) || FileAccessPolicy.IsRestricted(name))
            throw new ArgumentException("Use 1–64 lowercase letters, digits, hyphens or underscores. Start with a letter or digit.");
        return name;
    }

    public static string Template(string name, string description, string body)
    {
        ValidateName(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        return $"---\nname: {JsonSerializer.Serialize(name)}\ndescription: {JsonSerializer.Serialize(description.Trim())}\n---\n\n{body.Trim()}\n";
    }

    public IReadOnlyList<SkillInfo> List(string? category = null) =>
        Discover(_profile, _profile.Resolve("skills"), false)
            .Concat(Bundled.Value)
            .DistinctBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase)
            .Where(skill => category == null || string.Equals(category, skill.Category, StringComparison.OrdinalIgnoreCase))
            .OrderBy(skill => skill.Category, StringComparer.Ordinal)
            .ThenBy(skill => skill.Name, StringComparer.Ordinal)
            .ToArray();

    private static IEnumerable<SkillInfo> Discover(FileAccessPolicy scope, string root, bool bundled)
    {
        if (!Directory.Exists(root))
            yield break;
        foreach (var path in Children(scope.Resolve(root)))
        {
            if (File.Exists(Path.Join(path, MainFile)))
            {
                if (TryReadMetadata(scope, path, null, bundled) is { } info)
                    yield return info;
                continue;
            }

            foreach (var child in Children(path))
            {
                if (TryReadMetadata(scope, child, Path.GetFileName(path), bundled) is { } info)
                    yield return info;
            }
        }
    }

    private static IEnumerable<string> Children(string path) =>
        Directory.EnumerateDirectories(path, "*", new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden,
            IgnoreInaccessible = true
        }).Where(p => Slug().IsMatch(Path.GetFileName(p)) && !FileAccessPolicy.IsRestricted(Path.GetFileName(p)))
          .Take(1024)
          .Order(StringComparer.Ordinal);

    private static SkillInfo? TryReadMetadata(FileAccessPolicy scope, string folder, string? category, bool bundled)
    {
        var path = Path.Join(folder, MainFile);
        if (!File.Exists(path))
            return null;
        try
        {
            return Metadata(scope.ReadText(path, MaxFileBytes), path, category, bundled);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or YamlException)
        {
            // A malformed or unavailable skill must not hide every other guide in the profile.
            return null;
        }
    }

    /// <summary>Parse the contents between the two SKILL.md delimiters without resolving aliases.</summary>
    public static YamlMappingNode ParseHeader(string frontmatter)
    {
        if (string.IsNullOrWhiteSpace(frontmatter) || frontmatter.Length > 16_384)
            throw new ArgumentException("Use a nonempty skill header up to 16,384 characters.");
        var yaml = new YamlStream();
        try
        {
            // Check the event stream before allowing the representation model to build a graph.
            var parser = new Parser(new StringReader(frontmatter));
            var depth = 0;
            while (parser.MoveNext())
            {
                if (parser.Current is AnchorAlias || parser.Current is MappingStart or SequenceStart && ++depth > 32)
                    throw new ArgumentException("The skill header contains aliases or excessive nesting.");
                if (parser.Current is MappingEnd or SequenceEnd) depth--;
            }
            yaml.Load(new StringReader(frontmatter));
        }
        catch (YamlException ex)
        {
            throw new ArgumentException("Invalid YAML in the skill header.", ex);
        }
        if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode map)
            throw new ArgumentException("Use a single YAML mapping in the skill header.");
        return map;
    }

    private static SkillInfo? Metadata(string source, string path, string? category, bool bundled, bool requireFolderName = true)
    {
        var text = source.ReplaceLineEndings("\n");
        var end = text.IndexOf("\n---\n", StringComparison.Ordinal);
        if (!text.StartsWith("---\n", StringComparison.Ordinal) || end is < 4 or > 16384)
            throw new ArgumentException("Start SKILL.md with YAML frontmatter between two lines containing ---.");
        if (string.IsNullOrWhiteSpace(text[(end + 5)..]))
            throw new ArgumentException("Include instructions after the skill header.");
        var map = ParseHeader(text[4..end]);

        static YamlNode? Get(YamlNode? node, string key) =>
            node is YamlMappingNode mapping && mapping.Children.TryGetValue(key, out var value) ? value : null;
        static string? Scalar(YamlNode? node) => (node as YamlScalarNode)?.Value?.Trim();
        static string[] Values(YamlNode? node) => node is YamlSequenceNode list
            ? list.Children.Select(Scalar).OfType<string>().ToArray()
            : Scalar(node)?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

        var name = Scalar(Get(map, "name"));
        if (name == null || requireFolderName && name != Path.GetFileName(Path.GetDirectoryName(path)))
            throw new ArgumentException("The skill name in the header must match its folder name.");
        var description = Scalar(Get(map, "description"));
        if (string.IsNullOrEmpty(description) || description.Length > 1024)
            throw new ArgumentException("Include a short description in the skill header.");
        var platforms = Values(Get(map, "platforms"));
        var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
        if (platforms.Length > 0 && !platforms.Contains(os, StringComparer.OrdinalIgnoreCase))
            return null;
        var hermes = Get(Get(map, "metadata"), "hermes");
        return new SkillInfo(name, description, category, path)
        {
            IsBundled = bundled,
            DeclaredCategory = Scalar(Get(map, "category") ?? Get(hermes, "category")),
            Tags = Values(Get(hermes, "tags") ?? Get(map, "tags")),
            RelatedSkills = Values(Get(hermes, "related_skills") ?? Get(map, "related_skills"))
        };
    }

    private SkillInfo Find(string name)
    {
        var parts = name.Split('/');
        if (parts.Length is < 1 or > 2)
            throw new ArgumentException("Supply a skill name, optionally preceded by its category.");
        var key = ValidateName(parts[^1]);
        var category = parts.Length == 2 ? ValidateName(parts[0]) : null;
        return List(category).FirstOrDefault(skill => skill.Name == key) ??
            throw new FileNotFoundException("No matching skill is available for this profile and platform.");
    }

    private static string Resource(string supplied)
    {
        var parts = supplied.Replace('\\', '/').Split('/');
        if (parts.Length is < 2 or > 10 || !ResourceFolders.Contains(parts[0]) ||
            parts.Any(s => s is "" or "." or ".." || s.Contains(':') || FileAccessPolicy.IsRestricted(s)))
            throw new UnauthorizedAccessException("Use a relative file under references/, scripts/, templates/ or assets/.");
        return Path.Combine(parts);
    }

    public string Read(string name, string? filePath = null) => Read(Find(name), filePath);

    private string Read(SkillInfo skill, string? filePath)
    {
        var scope = skill.IsBundled ? Package : _profile;
        var path = string.IsNullOrEmpty(filePath) || filePath == MainFile ? skill.Path :
            Path.Join(Path.GetDirectoryName(skill.Path), Resource(filePath));
        return scope.ReadText(path, MaxFileBytes);
    }

    private Dictionary<string, string[]> LinkedFiles(SkillInfo skill)
    {
        var scope = skill.IsBundled ? Package : _profile;
        var root = Path.GetDirectoryName(skill.Path)!;
        var linked = new Dictionary<string, string[]>();
        foreach (var group in ResourceFolders)
        {
            var directory = scope.Resolve(Path.Join(root, group));
            if (!Directory.Exists(directory))
                continue;
            var files = Directory.EnumerateFiles(directory, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true, MaxRecursionDepth = 8, IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden
            }).Where(FileAccessPolicy.IsRegular)
              .Select(path => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'))
              .Where(path => !path.Split('/').Any(FileAccessPolicy.IsRestricted))
              .Take(200).Order(StringComparer.Ordinal).ToArray();
            if (files.Length != 0)
                linked[group] = files;
        }
        return linked;
    }

    internal ToolResult ListTool(JsonElement args)
    {
        var skills = List(args.Text("category"));
        var categories = skills.Select(s => s.Category).OfType<string>().Distinct().ToArray();
        return ToolJson.Result(new
        {
            success = true, count = skills.Count, categories,
            skills = skills.Select(s => new { s.Name, description = SecretRedactor.Redact(s.Description), s.Category })
        });
    }

    internal ToolResult ViewTool(JsonElement args, out SkillInfo skill)
    {
        skill = Find(args.Require("name"));
        var path = args.Text("file_path");
        return ToolJson.Result(new
        {
            success = true, skill.Name, description = SecretRedactor.Redact(skill.Description), skill.Tags, skill.RelatedSkills,
            content = SecretRedactor.Redact(Read(skill, path)), path = path ?? MainFile,
            linked_files = path == null ? LinkedFiles(skill) : null
        });
    }

    private string LocalPath(string name, string? category)
    {
        if (!string.IsNullOrEmpty(category))
            ValidateName(category);
        return _profile.Resolve(Path.Join("skills", category, ValidateName(name), MainFile));
    }

    internal static void ValidateSkill(string content, string path, string? category)
    {
        if (Encoding.UTF8.GetByteCount(content) > MaxFileBytes || content.Contains('\0'))
            throw new ArgumentException("Skill instructions must be UTF-8 text up to 256 KiB.");
        if (Metadata(content, path, category, false) == null)
            throw new ArgumentException("This skill does not support the current platform.");
    }

    public async Task SaveAsync(string name, string content, string? category = null, CancellationToken cancellationToken = default)
    {
        ValidateName(name);
        using var lease = await LibraryLease.AcquireAsync(_profile, cancellationToken).ConfigureAwait(false);
        var existing = List().FirstOrDefault(s => s.Name == name);
        var path = existing is { IsBundled: false } ? existing.Path : LocalPath(name, category ?? existing?.Category);
        ValidateSkill(content, path, category);
        cancellationToken.ThrowIfCancellationRequested();
        _profile.WriteAtomic(path, Encoding.UTF8.GetBytes(content), existing is { IsBundled: false });
        SkillUsage.Saved(_profile, name, existing is { IsBundled: false } ? null : "learn");
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        using var lease = await LibraryLease.AcquireAsync(_profile, cancellationToken).ConfigureAwait(false);
        var existing = Find(name);
        Archive(existing);
    }

    private void Archive(SkillInfo existing)
    {
        if (existing.IsBundled)
            throw new InvalidOperationException("Bundled skills are read-only.");
        var folder = _profile.Resolve(Path.GetDirectoryName(existing.Path)!);
        var trash = _profile.Resolve(Path.Join("trash", "skills"));
        Directory.CreateDirectory(trash);
        Directory.Move(folder, Path.Join(trash, existing.Name + "-" + Guid.NewGuid().ToString("N")));
        SkillUsage.Removed(_profile, existing.Name);
    }
}
