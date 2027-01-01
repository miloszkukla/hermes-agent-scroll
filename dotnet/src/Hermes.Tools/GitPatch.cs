using System.Text;
using Hermes.Context;

namespace Hermes.Tools;

/// <summary>Bounded unified diff of sanitized documents. Secret removal precedes hunk selection.</summary>
internal sealed class GitPatch(bool statOnly, string[] secrets, CancellationToken token)
{
    private readonly record struct Edit(char Sign, string Text);
    private readonly StringBuilder _diff = new();
    private readonly StringBuilder _stat = new();
    private readonly List<string> _untracked = new();
    private int _files, _added, _removed;
    private bool _cut;
    internal bool Omitted { get; set; }
    internal bool Full => _files >= 256 || _stat.Length >= 24_000;

    internal GitChangesReport Report()
    {
        if (_files != 0)
            _stat.AppendLine($"{_files} file{Plural(_files)} changed, {_added} insertion{Plural(_added)}(+), {_removed} deletion{Plural(_removed)}(-)");
        if (_cut)
            _diff.AppendLine("[Diff truncated]");
        return new(_stat.ToString().TrimEnd(), _diff.ToString().TrimEnd('\r', '\n'),
            _untracked.AsReadOnly(), _files == 0 && !Omitted, Omitted || _cut);

        static string Plural(int n) => n == 1 ? "" : "s";
    }

    private void Line(string text)
    {
        if (statOnly || _cut)
            return;
        if (_diff.Length + text.Length + 1 > 128_000)
        {
            _cut = true;
            return;
        }
        _diff.Append(text).Append('\n');
    }

    internal void Add(string path, byte[]? left, byte[]? right, string? oldMode, string? newMode, bool untracked)
    {
        token.ThrowIfCancellationRequested();
        var content = !left.AsSpan().SequenceEqual(right);
        if (!content && oldMode == newMode)
            return;
        if (Full)
        {
            Omitted = true;
            return;
        }
        _files++;
        if (untracked)
            _untracked.Add(path);
        Line($"diff --git a/{path} b/{path}");
        if (oldMode == null)
            Line("new file mode " + newMode);
        else if (newMode == null)
            Line("deleted file mode " + oldMode);
        else if (oldMode != newMode)
        {
            Line("old mode " + oldMode);
            Line("new mode " + newMode);
        }
        _stat.Append(' ').Append(path).Append(untracked ? " (untracked) | " : " | ");
        if (!content)
        {
            _stat.AppendLine("0");
            return;
        }
        var a = oldMode == null ? "/dev/null" : "a/" + path;
        var b = newMode == null ? "/dev/null" : "b/" + path;
        string before, after;
        try
        {
            before = Text(left);
            after = Text(right);
        }
        catch (InvalidDataException)
        {
            _stat.AppendLine($"Bin {left?.Length ?? 0} -> {right?.Length ?? 0} bytes");
            Line($"Binary files {a} and {b} differ");
            return;
        }
        if (before == after)
        {
            _stat.AppendLine("content changed");
            Line("[Edited text redacted or encoding changed.]");
            return;
        }
        if (before.Count(c => c == '\n') + after.Count(c => c == '\n') > 64_000)
        {
            _stat.AppendLine("line limit reached");
            Line("[Line limit reached.]");
            Omitted = true;
            return;
        }
        var edits = Compare(Lines(before), Lines(after));
        var added = edits.Count(e => e.Sign == '+');
        var removed = edits.Count(e => e.Sign == '-');
        _added += added;
        _removed += removed;
        _stat.Append(added + removed).Append(' ').Append('+', Math.Min(added, 24)).Append('-', Math.Min(removed, 24)).AppendLine();
        if (statOnly || _cut)
            return;
        Line("--- " + a);
        Line("+++ " + b);
        Hunks(edits);
    }

    private string Text(byte[]? data)
    {
        if (data == null)
            return "";
        var text = SecretRedactor.Redact(WorkspaceText.Decode(data, null).Content, secrets);
        var chars = text.Replace("\r\n", "\n", StringComparison.Ordinal).ToCharArray();
        for (var i = 0; i < chars.Length; ++i)
            if (chars[i] is not ('\n' or '\t') && GitInspection.Hidden(chars[i]))
                chars[i] = '\uFFFD';
        return new string(chars);
    }

    private static List<string> Lines(string text)
    {
        var lines = new List<string>();
        var at = 0;
        while (at < text.Length)
        {
            var end = text.IndexOf('\n', at);
            end = end < 0 ? text.Length : end + 1;
            lines.Add(text[at..end]);
            at = end;
        }
        return lines;
    }

    private List<Edit> Compare(List<string> before, List<string> after)
    {
        // Trim common ends before the bounded longest-common-subsequence calculation.
        var edits = new List<Edit>();
        var start = 0;
        var endA = before.Count;
        var endB = after.Count;
        while (start < endA && start < endB && before[start] == after[start])
            edits.Add(new(' ', before[start++]));
        while (endA > start && endB > start && before[endA - 1] == after[endB - 1])
        {
            endA--;
            endB--;
        }
        var a = start;
        var b = start;
        var width = endB - start + 1;
        if (a < endA && b < endB && (long)width * (endA - start + 1) <= 2_000_000)
        {
            var lcs = new int[width * (endA - start + 1)];
            for (var i = endA - 1; i >= start; --i)
            {
                token.ThrowIfCancellationRequested();
                for (var j = endB - 1; j >= start; --j)
                {
                    var p = (i - start) * width + j - start;
                    lcs[p] = before[i] == after[j] ? 1 + lcs[p + width + 1] : Math.Max(lcs[p + width], lcs[p + 1]);
                }
            }
            while (a < endA && b < endB)
            {
                var p = (a - start) * width + b - start;
                if (before[a] == after[b])
                {
                    edits.Add(new(' ', before[a++]));
                    b++;
                }
                else if (lcs[p + width] >= lcs[p + 1])
                    edits.Add(new('-', before[a++]));
                else
                    edits.Add(new('+', after[b++]));
            }
        }
        else if (a < endA && b < endB)
            Omitted = true; // Display a replacement hunk rather than claim minimum line counts.
        while (a < endA)
            edits.Add(new('-', before[a++]));
        while (b < endB)
            edits.Add(new('+', after[b++]));
        while (a < before.Count)
            edits.Add(new(' ', before[a++]));
        return edits;
    }

    private void Hunks(List<Edit> edits)
    {
        var at = 0;
        var oldLine = 1;
        var newLine = 1;
        while (at < edits.Count && !_cut)
        {
            var first = edits.FindIndex(at, e => e.Sign != ' ');
            if (first < 0)
                return;
            var start = Math.Max(at, first - 3);
            oldLine += start - at;
            newLine += start - at;
            var last = first;
            for (var i = first + 1; i < edits.Count && i <= last + 7; ++i)
                if (edits[i].Sign != ' ')
                    last = i;
            var end = Math.Min(edits.Count, last + 4);
            var oldCount = 0;
            var newCount = 0;
            for (var i = start; i < end; i++)
            {
                if (edits[i].Sign != '+')
                    oldCount++;
                if (edits[i].Sign != '-')
                    newCount++;
            }
            Line($"@@ -{Range(oldLine, oldCount)} +{Range(newLine, newCount)} @@");
            for (var i = start; i < end && !_cut; i++)
            {
                var edit = edits[i];
                var terminated = edit.Text.EndsWith('\n');
                Line(edit.Sign + (terminated ? edit.Text[..^1] : edit.Text));
                if (!terminated)
                    Line(@"\ No newline at end of file");
            }
            at = end;
            oldLine += oldCount;
            newLine += newCount;
        }

        static string Range(int line, int count) => count switch
        {
            0 => $"{line - 1},0", 1 => line.ToString(), _ => $"{line},{count}"
        };
    }
}
