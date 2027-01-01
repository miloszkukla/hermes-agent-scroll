using System.Text;
using System.Text.RegularExpressions;

namespace Hermes.Routines;

/// <summary>Autonomous delivery markers from main's gateway/response_filters.py. Keep chat history intact.</summary>
public static class ReportFilter
{
    private static readonly string[] Bracketed = ["[SILENT]", "[静默]", "[沉默]", "[审核]"];

    public static bool Silent(string reply)
    {
        string text = Regex.Replace(reply, @"\p{Cf}", "").Trim();
        if (text.Length == 0) return false;
        string leading = text;
        int ticks = text.Length - text.TrimStart('`').Length;
        if (ticks > 0 && text.IndexOf(text[..ticks], ticks, StringComparison.Ordinal) is var close && close > ticks &&
            !text.AsSpan(ticks, close - ticks).Contains('\n'))
            leading = text[ticks..close].Trim();
        string prefix = Canonical(leading);
        if (Bracketed.Any(marker => prefix.StartsWith(marker, StringComparison.Ordinal))) return true;
        string stripped = Unwrap(text);
        if (Damaged(stripped) || Marker(text) || Marker(stripped)) return true;
        var lines = text.ReplaceLineEndings("\n");
        int first = lines.IndexOf('\n');
        if (first < 0) return false;
        string opening = lines[..first].Trim();
        string closing = lines[(lines.LastIndexOf('\n') + 1)..].Trim();
        return Marker(opening) || Marker(Unwrap(opening)) || Marker(closing) || Marker(Unwrap(closing));
    }

    private static string Canonical(string text) => Regex.Replace(text.Trim().ToUpperInvariant(), @"\s+", " ")
        .Replace("[ ", "[").Replace(" ]", "]");

    private static string Unwrap(string text)
    {
        if (text.Length >= 6 && text.StartsWith("```", StringComparison.Ordinal) &&
            text.EndsWith("```", StringComparison.Ordinal))
        {
            string body = text[3..^3];
            return body[(body.IndexOf('\n') + 1)..].Trim();
        }
        return text.Length > 1 && text[0] == '`' && text[^1] == '`' ? text.Trim('`').Trim() : text;
    }

    private static bool Marker(string text)
    {
        if (text.Length is 0 or > 64) return false;
        static bool Match(string value) => Canonical(value) is "SILENT" or "NO_REPLY" or "NO REPLY" or
            "静默" or "沉默" or "审核" || Bracketed.Contains(Canonical(value));
        return Match(text) || Match(TrimEdges(text));
    }

    private static string TrimEdges(string text)
    {
        static bool Edge(char c) => c is not ('[' or ']') && char.IsPunctuation(c);
        int start = 0, end = text.Length;
        while (start < end && Edge(text[start])) start++;
        while (end > start && Edge(text[end - 1])) end--;
        return text[start..end].Trim();
    }

    // Treat a truncated or single-edit sentinel as silent only if it occupies the entire answer.
    private static bool Damaged(string text)
    {
        const string expected = "SILENT";
        if (text.Length > 128) return false;
        string form = TrimEdges(text.Normalize(NormalizationForm.FormKC).ToUpperInvariant());
        if (form.Length > 64 || !form.StartsWith('[')) return false;
        bool closed = form.EndsWith(']');
        string word = form[1..(closed ? form.Length - 1 : form.Length)].Trim();
        if (word.Any(c => c is '[' or ']' || char.IsWhiteSpace(c))) return false;
        if (!closed && expected.StartsWith(word, StringComparison.Ordinal)) return true;
        if (Math.Abs(word.Length - expected.Length) > 1) return false;
        if (word.Length != expected.Length)
        {
            var (shorter, longer) = word.Length < expected.Length ? (word, expected) : (expected, word);
            return Enumerable.Range(0, longer.Length).Any(i => longer.Remove(i, 1) == shorter);
        }
        int[] positions = Enumerable.Range(0, expected.Length).Where(i => word[i] != expected[i]).ToArray();
        return positions.Length <= 1 || positions is [var a, var b] && b == a + 1 &&
            word[a] == expected[b] && word[b] == expected[a];
    }
}
