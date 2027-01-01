using System.Text.RegularExpressions;
using Hermes.Context;

namespace Hermes.History;

internal static class HistoryText
{
    private static readonly Regex Hidden = new(
        @"<(?:think|thinking|reasoning|analysis)\b[^>]*>[\s\S]*?(?:</(?:think|thinking|reasoning|analysis)>|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Escape = new(
        @"(?:\x1b\]|\x9d)[^\a\x1b]*(?:\a|\x1b\\|\z)|(?:\x1b\[|\x9b)[0-?]*[ -/]*[@-~]|" +
        @"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f-\x9f\u200b-\u200f\u2028-\u202f\u2060-\u206f\ufeff]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Embedded = new(@"data:[a-z0-9./+-]+;base64,[A-Za-z0-9/+=_-]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.NonBacktracking);

    internal static string Clean(string text, IReadOnlyList<string> secrets)
    {
        text = Escape.Replace(text, "");
        text = Hidden.Replace(text, "");
        text = Embedded.Replace(text, "[Attachment omitted]");
        return SecretRedactor.Redact(text, secrets).Trim();
    }

    internal static string Preview(string text) => Spaces.Replace(Clip(text, 220), " ");

    internal static string Clip(string text, int limit, int match = 0)
    {
        if (text.Length <= limit)
            return text;
        var start = Math.Clamp(match - limit / 4, 0, text.Length - limit);
        var end = start + limit;
        if (char.IsLowSurrogate(text[start]))
            start++;
        if (char.IsHighSurrogate(text[end - 1]))
            end--;
        return (start == 0 ? "" : "…") + text[start..end] + (end == text.Length ? "" : "…");
    }
}
