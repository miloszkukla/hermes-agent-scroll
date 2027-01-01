using System.Text;
using System.Text.RegularExpressions;

namespace Hermes.Tools;

/// <summary>The V4A patch form used by Hermes and Codex. Context lines retain their original bytes.</summary>
internal static partial class PatchBody
{
    internal sealed record Operation(string Action, string Path, string? Destination, List<string> Lines);

    [GeneratedRegex(@"^\*\*\* (Update|Add|Delete|Move) File:\s*(.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex Header();

    internal static IReadOnlyList<Operation> Parse(string body)
    {
        if (body.Length > 256 * 1024 || body.Contains('\0'))
            throw new ArgumentException("Supply a patch of at most 256 KiB.");
        var lines = body.Trim().Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines[0] != "*** Begin Patch" || lines[^1] != "*** End Patch")
            throw new ArgumentException("Enclose the patch in *** Begin Patch and *** End Patch.");
        var operations = new List<Operation>();
        for (var i = 1; i < lines.Length - 1; i++)
        {
            var line = lines[i];
            if (string.IsNullOrEmpty(line) || line == @"\ No newline at end of file")
                continue;
            var header = Header().Match(line);
            if (header.Success)
            {
                var action = header.Groups[1].Value;
                var path = header.Groups[2].Value.Trim();
                string? destination = null;
                if (action == "Move")
                {
                    var arrow = path.IndexOf("->", StringComparison.Ordinal);
                    if (arrow < 1)
                        throw new ArgumentException("Use *** Move File: source -> destination.");
                    destination = path[(arrow + 2)..].Trim();
                    path = path[..arrow].Trim();
                }
                operations.Add(new(action, path, destination, []));
                if (operations.Count > 64)
                    throw new ArgumentException("Split this patch into at most 64 operations per call.");
                continue;
            }
            if (operations.Count == 0)
                throw new ArgumentException("Expected a patch operation.");
            var current = operations[^1];
            if (current.Action == "Update" && current.Lines.Count == 0 && line.StartsWith("*** Move to: ", StringComparison.Ordinal))
            {
                operations[^1] = current with { Destination = line[13..].Trim() };
                continue;
            }
            if (line == "*** End of File" && current.Action == "Update")
                continue;
            var valid = current.Action switch
            {
                "Add" => line.StartsWith('+'),
                "Update" => line[0] is ' ' or '-' or '+' || line.StartsWith("@@", StringComparison.Ordinal),
                _ => false
            };
            if (!valid)
                throw new ArgumentException($"Unexpected patch content at line {i + 1}.");
            current.Lines.Add(line);
        }
        if (operations.Count == 0)
            throw new ArgumentException("The patch has no operations.");
        return operations;
    }

    private sealed record Line(string Text, string Ending);

    private static List<Line> SplitLines(string original)
    {
        if (original.Count('\n') > 300_000)
            throw new ArgumentException("Use an exact replacement for files over 300,000 lines.");
        var source = new List<Line>();
        for (var offset = 0; offset < original.Length;)
        {
            var end = original.IndexOf('\n', offset);
            if (end < 0)
            {
                source.Add(new Line(original[offset..], ""));
                break;
            }
            var crlf = end > offset && original[end - 1] == '\r';
            source.Add(new Line(original[offset..(crlf ? end - 1 : end)], crlf ? "\r\n" : "\n"));
            offset = end + 1;
        }
        return source;
    }

    internal static string Update(string original, List<string> patch, CancellationToken token)
    {
        if (!patch.Any(line => line[0] is '+' or '-'))
            throw new ArgumentException("An update needs at least one changed line.");
        var source = SplitLines(original);
        var position = 0;
        var count = 0;
        while (position < patch.Count)
        {
            token.ThrowIfCancellationRequested();
            if (++count > 500)
                throw new ArgumentException("Split this update into at most 500 hunks.");
            var hint = patch[position].StartsWith("@@", StringComparison.Ordinal) ? patch[position++].Trim('@', ' ') : "";
            var start = position;
            while (position < patch.Count && !patch[position].StartsWith("@@", StringComparison.Ordinal))
                position++;
            var hunk = patch.GetRange(start, position - start);
            if (hunk.Any(line => line[0] is '+' or '-'))
                Apply(source, hunk, hint, token);
        }
        var output = new StringBuilder();
        for (var i = 0; i < source.Count; i++)
        {
            var line = source[i];
            output.Append(line.Text).Append(line.Ending == "" && i != source.Count - 1 ? "\n" : line.Ending);
        }
        return output.ToString();
    }

    private static void Apply(List<Line> lines, List<string> hunk, string hint, CancellationToken token)
    {
        var before = hunk.Where(s => s[0] != '+').Select(s => s[1..]).ToArray();
        if (before.Length == 0)
        {
            var index = lines.Count;
            if (hint.Length != 0)
            {
                var hits = lines.Select((line, i) => (line.Text, i))
                    .Where(x => x.Text.Contains(hint, StringComparison.Ordinal)).Take(2).ToArray();
                if (hits.Length != 1)
                    throw new ArgumentException("An insertion hint must identify one line.");
                index = hits[0].i + 1;
            }
            var ending = index > 0 && lines[index - 1].Ending.Length > 0 ? lines[index - 1].Ending : "\n";
            lines.InsertRange(index, hunk.Select(s => new Line(s[1..], ending)));
            return;
        }
        var at = FindUnique(lines, before, false, token);
        if (at < 0)
            at = FindUnique(lines, before, true, token);
        if (at < 0)
            throw new ArgumentException("The patch hunk was not found. Read the file and refresh the context.");
        var next = at;
        var removedEndings = new Queue<string>();
        var replaced = new List<Line>();
        foreach (var value in hunk)
        {
            switch (value[0])
            {
                case ' ':
                    replaced.Add(lines[next++]);
                    break;
                case '-':
                    removedEndings.Enqueue(lines[next++].Ending);
                    break;
                case '+':
                    var ending = removedEndings.TryDequeue(out var old) ? old : lines[Math.Max(0, next - 1)].Ending;
                    replaced.Add(new Line(value[1..], ending));
                    break;
            }
        }
        lines.RemoveRange(at, before.Length);
        lines.InsertRange(at, replaced);
    }

    // Match whole lines, optionally tolerating trailing whitespace. Never choose between ambiguous locations.
    private static int FindUnique(List<Line> lines, string[] before, bool trim, CancellationToken token, bool indent = false)
    {
        bool Equal(string a, string b) => indent ? a.AsSpan().Trim(" \t").SequenceEqual(b.AsSpan().Trim(" \t")) :
            trim ? a.AsSpan().TrimEnd().SequenceEqual(b.AsSpan().TrimEnd()) : a == b;
        var found = -1;
        var checks = 0;
        for (var i = 0; i <= lines.Count - before.Length; i++)
        {
            if ((i & 1023) == 0)
                token.ThrowIfCancellationRequested();
            if (!Equal(lines[i].Text, before[0]))
                continue;
            var offset = 1;
            while (offset < before.Length && Equal(lines[i + offset].Text, before[offset]))
            {
                if (++checks > 2_000_000)
                    throw new ArgumentException("Use a shorter, more distinctive patch context.");
                offset++;
            }
            if (offset != before.Length)
                continue;
            if (found >= 0)
                throw new ArgumentException("The patch matches multiple locations. Add unique context lines.");
            found = i;
        }
        return found;
    }
}
