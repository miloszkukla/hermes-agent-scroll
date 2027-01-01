using System.Text;
using System.Text.Json;

namespace Hermes.Tools;

internal static class TextPatch
{
    internal const int MaxDiffLength = 256 * 1024;

    internal static string Apply(string original, JsonElement args) => Apply(original, args, null, out _);

    internal static string Apply(string original, JsonElement args, CancellationToken? workspaceToken, out string? note)
    {
        note = null;
        var before = args.Require("old_string", allowEmpty: true);
        var after = args.Require("new_string", allowEmpty: true);
        if (before.Length == 0 || before == after)
            throw new ArgumentException("Supply non-empty old_string and a different new_string.");
        if (original.Contains("\r\n", StringComparison.Ordinal) && original.Count('\n') == original.Count('\r'))
        {
            before = before.ReplaceLineEndings("\r\n");
            after = after.ReplaceLineEndings("\r\n");
        }

        var first = original.IndexOf(before, StringComparison.Ordinal);
        var all = args.Flag("replace_all");
        if (first < 0 && workspaceToken is { } token)
            return PatchBody.ReplaceLines(original, before, after, token, out note);
        if (first < 0)
            throw new ArgumentException("old_string was not found. Read the file again and include exact context.");
        if (!all && first != original.LastIndexOf(before, StringComparison.Ordinal))
            throw new ArgumentException("old_string occurs more than once. Add context or use replace_all.");
        var replacementCount = original.AsSpan().Count(before.AsSpan());
        if (original.Length + (long)(after.Length - before.Length) * replacementCount > WorkspaceFiles.MaxFileBytes)
            throw new ArgumentException("The replacement would make the file too large.");
        return original.Replace(before, after, StringComparison.Ordinal);
    }

    // One contiguous hunk. Keep changed ranges intact even when the file is too large to show in full.
    internal static string Diff(string name, string? original, string? changed)
    {
        static string[] Lines(string? text) => string.IsNullOrEmpty(text) ? [] : text.ReplaceLineEndings("\n").Split('\n');
        var before = Lines(original);
        var after = Lines(changed);
        var start = 0;
        while (start < before.Length && start < after.Length && before[start] == after[start])
            start++;
        var suffix = 0;
        while (suffix < before.Length - start && suffix < after.Length - start && before[^(suffix + 1)] == after[^(suffix + 1)])
            suffix++;

        var offset = Math.Max(0, start - 3);
        var leave = Math.Min(3, suffix);
        var removedEnd = before.Length - suffix;
        var addedEnd = after.Length - suffix;
        var a = original == null ? "/dev/null" : $"a/{name}";
        var b = changed == null ? "/dev/null" : $"b/{name}";
        var builder = new StringBuilder($"--- {a}\n+++ {b}\n");
        builder.Append($"@@ -{(before.Length == 0 ? 0 : offset + 1)},{removedEnd + leave - offset}");
        builder.Append($" +{(after.Length == 0 ? 0 : offset + 1)},{addedEnd + leave - offset} @@\n");
        for (var i = offset; i < start; i++) builder.Append(' ').Append(before[i]).Append('\n');
        for (var i = start; i < removedEnd; i++) builder.Append('-').Append(before[i]).Append('\n');
        for (var i = start; i < addedEnd; i++) builder.Append('+').Append(after[i]).Append('\n');
        for (var i = 0; i < leave; i++) builder.Append(' ').Append(before[removedEnd + i]).Append('\n');
        if (original != changed && start == before.Length && start == after.Length)
            builder.Append("(Line endings or file existence changed.)\n");
        if (builder.Length > MaxDiffLength)
            throw new InvalidOperationException("The requested change is too large to review. Split it into smaller edits.");
        return builder.ToString();
    }
}
