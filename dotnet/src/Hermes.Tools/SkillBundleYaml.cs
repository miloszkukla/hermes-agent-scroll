using System.Globalization;
using System.Text;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Hermes.Tools;

public sealed partial class SkillBundleCatalog
{
    private static ArgumentException InvalidDefinition() =>
        new("Use one YAML mapping with a safe name, 1–16 skill identifiers and optional description and instruction.");

    private static bool SafeText(string text, string[] secrets, bool multiline = false)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (multiline && rune.Value is '\n' or '\r' or '\t') continue;
            if (rune == Rune.ReplacementChar || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control
                or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
        }
        return !HasSecret(text, secrets);
    }

    private static string Field(string value, int limit, string[] secrets, bool multiline = false)
    {
        if (value == null || value.Length > limit || !SafeText(value, secrets, multiline))
            throw new ArgumentException("Check the field length and remove credentials and hidden characters.");
        return value.Trim();
    }

    private static string Member(string member, string[] secrets)
    {
        var id = Field(member, 129, secrets);
        var parts = id.Split('/');
        if (parts.Length > 2 || parts.Any(part => part.Length is 0 or > 64 || !char.IsAsciiLetterOrDigit(part[0]) ||
            part.AsSpan().IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789_-") >= 0 ||
            FileAccessPolicy.IsRestricted(part))) throw InvalidDefinition();
        return id;
    }

    private static SkillBundleInfo Define(string name, IReadOnlyList<string> skills, string description,
        string instruction, string file, string[] secrets)
    {
        name = Field(name, 128, secrets);
        string slug = Slug(name);
        if (name.Contains('/') || name.Contains('\\') || slug.Length is 0 or > 64 ||
            FileAccessPolicy.IsRestricted(slug) || HasSecret(slug, secrets) || skills == null ||
            skills.Count is 0 or > MaxMembers) throw InvalidDefinition();
        var ids = skills.Take(MaxMembers + 1).Select(value => Member(value, secrets)).ToArray();
        if (ids.Length is 0 or > MaxMembers) throw InvalidDefinition();
        description = Field(description, 512, secrets);
        if (description.Length == 0) description = $"Load {ids.Length} skills as a bundle";
        instruction = Field(instruction, 4000, secrets, multiline: true);
        return new(name, slug, description, instruction, Array.AsReadOnly(ids), file);
    }

    // Consume only the four permitted fields. No object construction, implicit type conversion,
    // aliases, merge keys, explicit tags, multi-document streams or duplicate keys.
    private static SkillBundleInfo Parse(string file, string text, string[] secrets)
    {
        if (!SafeText(text, secrets, multiline: true)) throw InvalidDefinition();
        var parser = new Parser(new StringReader(text));
        T Next<T>() where T : ParsingEvent
        {
            if (!parser.MoveNext() || parser.Current is not T current ||
                current is NodeEvent node && (!node.Anchor.IsEmpty || !node.Tag.IsEmpty))
                throw InvalidDefinition();
            return current;
        }

        Next<StreamStart>();
        Next<DocumentStart>();
        Next<MappingStart>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? name = null;
        string description = "", instruction = "";
        var skills = new List<string>();
        while (Next<ParsingEvent>() is var item && item is not MappingEnd)
        {
            if (item is not Scalar key || !seen.Add(key.Value)) throw InvalidDefinition();
            switch (key.Value)
            {
                case "name": name = Next<Scalar>().Value; break;
                case "description": description = Next<Scalar>().Value.Trim(); break;
                case "instruction": instruction = Next<Scalar>().Value; break;
                case "skills":
                    Next<SequenceStart>();
                    while (Next<ParsingEvent>() is var member && member is not SequenceEnd)
                    {
                        if (member is not Scalar scalar || skills.Count == MaxMembers) throw InvalidDefinition();
                        skills.Add(scalar.Value);
                    }
                    break;
                default: throw InvalidDefinition();
            }
        }
        Next<DocumentEnd>();
        Next<StreamEnd>();
        return Define(string.IsNullOrEmpty(name) ? Path.GetFileNameWithoutExtension(file) : name,
            skills, description, instruction, file, secrets);
    }

    private static string Serialize(SkillBundleInfo definition, bool includeDescription)
    {
        static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"")
            .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t") + "\"";

        var text = new StringBuilder("name: ").Append(Quote(definition.Name)).Append("\nskills:\n");
        foreach (string member in definition.Skills) text.Append("  - ").Append(Quote(member)).Append('\n');
        if (includeDescription) text.Append("description: ").Append(Quote(definition.Description)).Append('\n');
        if (definition.Instruction.Length > 0) text.Append("instruction: ").Append(Quote(definition.Instruction)).Append('\n');
        return text.ToString();
    }
}
