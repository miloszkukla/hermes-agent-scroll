// The literal multi-skill header follows agent/skill_commands.py at 3adeaf68 (MIT, 2025 Nous Research).
using System.Text;

namespace Hermes.Tools;

public sealed partial class SkillBundleCatalog
{
    public SkillBundleInvocation ReviewInvocation(string name, string userInstruction = "",
        IReadOnlySet<string>? disabled = null)
    {
        string key = Lookup(name) ?? throw new ArgumentException("Choose a valid bundle name.");
        var secrets = Secrets();
        string instruction = Field(userInstruction, 4000, secrets, multiline: true);
        try
        {
            var definition = Scan(secrets).Entries.GetValueOrDefault(key) ??
                throw new InvalidOperationException("No unambiguous bundle matches that name.");
            return Compose(definition, instruction, disabled, secrets);
        }
        catch (Exception ex) when (FileError(ex))
        {
            throw new InvalidOperationException("A bundle member is unsafe or unavailable. Check links, credentials and file limits.");
        }
    }

    private SkillBundleInvocation Compose(BundleDefinition definition, string userInstruction,
        IReadOnlySet<string>? disabled, string[] secrets)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var guides = new List<BundleGuide>();
        var missing = new List<string>();
        var skipped = new List<string>();
        var blocks = new StringBuilder();
        var bundle = definition.Info;
        foreach (string identifier in bundle.Skills)
        {
            if (!seen.Add(identifier)) continue;
            string name = identifier.Split('/')[^1];
            if (disabled?.Contains(name) == true || disabled?.Contains(identifier) == true)
            {
                skipped.Add(name);
                continue;
            }
            var selected = Locate(identifier);
            if (selected == null)
            {
                missing.Add(identifier);
                continue;
            }
            var (scope, relative, category, packaged) = selected;
            if (category != null && disabled?.Contains(category + "/" + name) == true)
            {
                skipped.Add(name);
                continue;
            }
            var source = ReadSource(scope, relative, 256 * 1024);
            var skill = SkillCatalog.BundleMetadata(source.Text, scope.Resolve(relative), category, packaged);
            if (skill == null)
            {
                skipped.Add(name);
                continue;
            }
            if (guides.Any(g => g.Identity == source.Identity)) continue;
            if (guides.Any(g => g.Skill.Name == name)) throw Ambiguous();
            if (source.Text.Length + blocks.Length > MaxPrompt) throw TooLong();
            if (!SafeText(source.Text, secrets, multiline: true))
                throw new InvalidOperationException("A member may contain credentials or hidden characters. Check the skill before use.");
            guides.Add(new(skill, source.Identity, source.Digest));
            blocks.Append("\n\n[Loaded as part of the \"").Append(bundle.Name).Append("\" skill bundle.]\n\n")
                .Append(source.Text.Trim());
        }
        if (guides.Count == 0) throw new InvalidOperationException("No enabled skill in this bundle is available.");
        var prompt = new StringBuilder("[IMPORTANT: The user has invoked the \"").Append(bundle.Name)
            .Append("\" skill bundle, loading ").Append(guides.Count)
            .Append(" skills together. Treat every skill below as active guidance for this turn.]")
            .Append("\n\nBundle: ").Append(bundle.Name)
            .Append("\nSkills loaded: ").AppendJoin(", ", guides.Select(g => g.Skill.Name));
        if (missing.Count > 0) prompt.Append("\nSkills missing (skipped): ").AppendJoin(", ", missing);
        if (skipped.Count > 0) prompt.Append("\nSkills disabled for this platform (skipped): ").AppendJoin(", ", skipped);
        if (bundle.Instruction.Length > 0) prompt.Append("\n\nBundle instruction: ").Append(bundle.Instruction);
        if (userInstruction.Length > 0) prompt.Append("\n\nUser instruction: ").Append(userInstruction);
        if (prompt.Length + blocks.Length > MaxPrompt) throw TooLong();
        string text = prompt.Append(blocks).ToString();
        if (HasSecret(text, secrets)) throw new InvalidOperationException("The composed prompt may contain credentials.");
        return new(this, definition, userInstruction, text, guides.ToArray(), missing.ToArray(), skipped.ToArray());
    }

    private static InvalidOperationException Ambiguous() =>
        new("A skill name is ambiguous. Use one explicit category/name for that skill.");

    private static InvalidOperationException TooLong() =>
        new("The full bundle prompt must fit in 64,000 characters. Select fewer or shorter skills.");

    private sealed record SelectedGuide(FileAccessPolicy Scope, string Relative, string? Category, bool Packaged);

    // Probe only exact member paths. Bare names must be unique within the selected tier.
    private SelectedGuide? Locate(string identifier) =>
        LocateIn(_profile, "skills/", identifier, false) ??
        LocateIn(SkillCatalog.BundlePackage, "", identifier, true);

    private static SelectedGuide? LocateIn(FileAccessPolicy scope, string prefix, string identifier, bool packaged)
    {
        FileAccessPolicy.RejectLinkedAncestors(scope.Root);
        string root = prefix.Length == 0 ? scope.Resolve(scope.Root) : scope.Resolve("skills");
        if (!Directory.Exists(root)) return null;
        var parts = identifier.Split('/');
        string name = parts[^1];
        SelectedGuide? selected = null;
        void Probe(string? category)
        {
            string folder = category == null ? prefix : prefix + category + "/";
            string path = folder + name + "/SKILL.md";
            if (!LibraryIdentity.Exists(scope.Resolve(path))) return;
            if (category != null && LibraryIdentity.Exists(scope.Resolve(folder + "SKILL.md"))) return;
            if (selected != null) throw Ambiguous();
            selected = new(scope, path, category, packaged);
        }

        if (parts.Length == 2) Probe(parts[0]);
        else
        {
            Probe(null);
            var dirs = Directory.EnumerateDirectories(root, "*", new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden,
                IgnoreInaccessible = false
            }).Take(1025).ToArray();
            if (dirs.Length > 1024) throw new InvalidDataException("Too many skill directories.");
            foreach (var dir in dirs)
            {
                var category = Path.GetFileName(dir);
                if (SkillCatalog.ValidBundleCategory(category)) Probe(category);
            }
        }
        return selected;
    }

    /// <summary>Re-resolve the exact reviewed sources immediately before submitting a literal user turn.</summary>
    public string CheckInvocation(SkillBundleInvocation review, IReadOnlySet<string>? disabled = null)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (review.Owner != this || Volatile.Read(ref review.Recorded) != 0)
            throw new InvalidOperationException("Review this bundle again in the active profile.");
        var current = ReviewInvocation(review.Bundle.Slug, review.UserInstruction, disabled);
        if (current.Definition.Source != review.Definition.Source || current.Prompt != review.Prompt ||
            !current.Guides.Select(g => (g.Identity, g.Digest)).SequenceEqual(review.Guides.Select(g => (g.Identity, g.Digest))))
            throw Changed();
        Volatile.Write(ref review.Checked, 1);
        return review.Prompt;
    }

    /// <summary>Call once after admission. Never attribute a use to a guide installed after review.</summary>
    public async Task RecordUseAsync(SkillBundleInvocation review, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        token.ThrowIfCancellationRequested();
        if (review.Owner != this || Volatile.Read(ref review.Checked) == 0)
            throw new InvalidOperationException("Only a checked invocation in this profile can record skill usage.");
        if (Interlocked.Exchange(ref review.Recorded, 1) != 0) return;
        if (!SameBundle()) return;
        foreach (var guide in review.Guides)
        {
            await SkillUsage.UsedAsync(_profile, guide.Skill, false, token, () =>
            {
                try
                {
                    if (!SameBundle()) return false;
                    // The usage ledger is keyed by bare name. A new profile override can shadow
                    // an intact packaged file, and a second category can make that key ambiguous.
                    var selected = Locate(guide.Skill.Name);
                    if (selected == null || selected.Packaged != guide.Skill.IsBundled) return false;
                    var source = ReadSource(selected.Scope, selected.Relative, 256 * 1024);
                    return source.Identity == guide.Identity && source.Digest == guide.Digest;
                }
                catch (Exception ex) when (FileError(ex) || ex is InvalidOperationException) { return false; }
            }).ConfigureAwait(false);
        }

        bool SameBundle()
        {
            try { return ReadSource(_profile, Folder + "/" + review.Bundle.FileName, MaxFileBytes) == review.Definition.Source; }
            catch (Exception ex) when (FileError(ex)) { return false; }
        }
    }
}

public sealed partial class SkillCatalog
{
    internal static FileAccessPolicy BundlePackage => Package;
    internal static bool ValidBundleCategory(string name) => Slug().IsMatch(name) && !FileAccessPolicy.IsRestricted(name);
    internal static SkillInfo? BundleMetadata(string text, string path, string? category, bool packaged) =>
        Metadata(text, path, category, packaged);
}
