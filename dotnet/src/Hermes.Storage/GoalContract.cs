using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Hermes.Context;

namespace Hermes.Storage;

/// <summary>Reviewed plain text that limits a goal. None of these fields grants execution permission.</summary>
public sealed record GoalContract(string Outcome = "", string Verification = "", string Constraints = "",
    string Boundaries = "", string StopWhen = "")
{
    private static readonly Regex Private = new(
        @"</?(?:think|thinking|thought|reasoning|analysis|reasoning_scratchpad|mm:think|思考|反思|推理|推敲|system|developer|assistant|tool)\b" +
        @"|<\||data:[^,\s]{0,80};base64,|\[(?:REDACTED|hidden)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public void Validate()
    {
        int length = 0;
        foreach (var (_, value) in Fields())
        {
            if (value == null || value.Length > 1_000 || value.Trim() != value ||
                value.Length > 0 && !Readable(value))
                throw new ArgumentException("Use one readable line of up to 1,000 characters per contract field. Remove private data.");
            length += value.Length;
        }
        if (length is 0 or > 3_000)
            throw new ArgumentException("Supply at least one contract field and at most 3,000 characters in total.");
    }

    internal static bool Readable(string text)
    {
        if (SystemPromptBuilder.ContainsSuspiciousInstructions(text) || SecretRedactor.Redact(text) != text) return false;
        foreach (var rune in text.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned ||
                rune.Value is 0xfffd or 0x034f or 0x115f or 0x1160 or 0x3164 or 0xffa0 or >= 0xfe00 and <= 0xfe0f or
                    >= 0xe0100 and <= 0xe01ef)
                return false;
        var normalized = text.Normalize(NormalizationForm.FormKC);
        return !Private.IsMatch(normalized) && SecretRedactor.Redact(normalized) == normalized;
    }

    internal IEnumerable<(string Label, string Value)> Fields()
    {
        yield return ("Outcome", Outcome);
        yield return ("Verification", Verification);
        yield return ("Constraints", Constraints);
        yield return ("Boundaries", Boundaries);
        yield return ("Stop when", StopWhen);
    }

    public string Describe()
    {
        Validate();
        return string.Join("\n", Fields().Where(f => f.Value.Length > 0).Select(f => $"{f.Label}   {f.Value}"));
    }

    public override string ToString() => "Goal contract";
}
