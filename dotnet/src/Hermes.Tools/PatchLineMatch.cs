using System.Globalization;
using System.Text;

namespace Hermes.Tools;

internal static partial class PatchBody
{
    // Fallback for workspace edits only. No approximate substring matching or replacement
    // of multiple loosely matched regions. The operator always sees the resulting diff.
    internal static string ReplaceLines(string original, string before, string after, CancellationToken token, out string note)
    {
        token.ThrowIfCancellationRequested();
        var source = SplitLines(original);
        var expected = SplitLines(before);
        var proposed = SplitLines(after);
        var numbered = expected.Any(line => Prefix(line.Text, out _) > 0) &&
            !source.Any(line => Prefix(line.Text, out _) > 0);
        int? firstNumber = null;
        if (numbered)
        {
            firstNumber = RemoveNumbers(expected);
            if (proposed.Any(line => Prefix(line.Text, out _) > 0))
                RemoveNumbers(proposed);
        }
        var anchor = expected.FindIndex(line => !string.IsNullOrWhiteSpace(line.Text));
        if (anchor < 0) throw new ArgumentException("Use exact, non-blank context for this replacement.");

        var wanted = expected.Select(line => line.Text).ToArray();
        var at = FindUnique(source, wanted, false, token);
        if (at < 0) at = FindUnique(source, wanted, true, token);
        if (at < 0) at = FindUnique(source, wanted, true, token, indent: true);
        if (at < 0 || firstNumber != null && firstNumber != at + 1)
            throw new ArgumentException("old_string was not found at a unique matching location. Read the file and include exact context.");

        var oldPrefix = Indent(expected[anchor].Text);
        var filePrefix = Indent(source[at + anchor].Text);
        for (var i = 0; i < expected.Count; i++)
        {
            var row = expected[i].Text;
            if (string.IsNullOrWhiteSpace(row)) continue;
            var actual = source[at + i].Text;
            if (!row.StartsWith(oldPrefix, StringComparison.Ordinal) || !actual.StartsWith(filePrefix, StringComparison.Ordinal) ||
                !row.AsSpan(oldPrefix.Length).TrimEnd().SequenceEqual(actual.AsSpan(filePrefix.Length).TrimEnd()))
                throw new ArgumentException("The block's relative indentation changed. Include exact context from a fresh read.");
        }

        // Treat an unnumbered replacement like a substring edit. A copied read_file page,
        // however, has a display newline even when the real last line has none.
        var last = source[at + expected.Count - 1];
        var consumeEnding = numbered || expected[^1].Ending.Length != 0;
        if (consumeEnding && last.Ending.Length == 0 && !numbered)
            throw new ArgumentException("The file has no final newline. Match its last line without a trailing newline.");
        var start = 0;
        for (var i = 0; i < at; i++) start += source[i].Text.Length + source[i].Ending.Length;
        var end = start;
        for (var i = at; i < at + expected.Count; i++) end += source[i].Text.Length + source[i].Ending.Length;
        if (!consumeEnding) end -= last.Ending.Length;

        var replacement = new StringBuilder();
        var ending = source[at].Ending.Length != 0 ? source[at].Ending : at > 0 ? source[at - 1].Ending : "\n";
        for (var i = 0; i < proposed.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var text = proposed[i].Text;
            if (i < expected.Count && expected[i].Text == text)
                replacement.Append(source[at + i].Text);
            else if (oldPrefix != filePrefix && !string.IsNullOrWhiteSpace(text))
                replacement.Append(filePrefix).Append(text.StartsWith(oldPrefix, StringComparison.Ordinal)
                    ? text.AsSpan(oldPrefix.Length) : text.AsSpan().TrimStart(" \t"));
            else
                replacement.Append(text);
            if (i < expected.Count && source[at + i].Ending.Length != 0) ending = source[at + i].Ending;
            if (numbered && i == proposed.Count - 1)
                replacement.Append(last.Ending);
            else if (proposed[i].Ending.Length != 0)
                replacement.Append(ending);
            if (original.Length - (end - start) + replacement.Length > WorkspaceFiles.MaxFileBytes)
                throw new ArgumentException("The replacement would make the file too large.");
        }
        note = numbered ? "Matched a unique block after removing read_file line numbers. Use the file text without N| prefixes." :
            "Matched a unique whole-line block accounting for indentation, trailing whitespace or line endings.";
        return string.Concat(original.AsSpan(0, start), replacement.ToString(), original.AsSpan(end));
    }

    private static string Indent(string text) => text[..(text.Length - text.AsSpan().TrimStart(" \t").Length)];

    private static int Prefix(string line, out int number)
    {
        number = 0;
        var bar = line.IndexOf('|');
        return bar > 0 && int.TryParse(line.AsSpan(0, bar), NumberStyles.None, CultureInfo.InvariantCulture, out number)
            && number > 0 ? bar + 1 : 0;
    }

    private static int RemoveNumbers(List<Line> lines)
    {
        int? first = null;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line.Text)) continue;
            var prefix = Prefix(line.Text, out var number);
            first ??= number - i;
            if (prefix == 0 || first < 1 || number - i != first)
                throw new ArgumentException("The read_file line numbers are inconsistent. Remove the prefixes from both strings.");
            lines[i] = line with { Text = line.Text[prefix..] };
        }
        return first!.Value;
    }
}
