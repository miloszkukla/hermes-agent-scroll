namespace Hermes.History;

/// <summary>Group quoted phrases and literals into OR groups of AND and NOT terms.</summary>
internal sealed class SearchTerms
{
    private sealed record Term(string Text, bool Negative, bool Prefix)
    {
        internal int Find(string text)
        {
            var start = 0;
            while (start < text.Length)
            {
                var index = text.IndexOf(Text, start, StringComparison.OrdinalIgnoreCase);
                if (index < 0 || !Prefix || index == 0 || !char.IsLetterOrDigit(text[index - 1]) && text[index - 1] != '_')
                    return index;
                start = index + 1;
            }
            return -1;
        }
    }

    private readonly Term[][] _groups;
    private readonly bool _canRelax;
    internal string[][] Positives { get; }

    private SearchTerms(Term[][] groups, bool canRelax)
    {
        _groups = groups;
        _canRelax = canRelax;
        Positives = groups.Select(group => group.Where(term => !term.Negative).Select(term => term.Text).ToArray()).ToArray();
    }

    internal SearchTerms? Relax() => _canRelax
        ? new SearchTerms(_groups[0].Select(term => new[] { term }).ToArray(), false) : null;

    // Re-check the match after redaction. A hidden credential must never count as a hit.
    internal int Index(string text)
    {
        foreach (var group in _groups)
        {
            var first = int.MaxValue;
            var accepted = true;
            foreach (var term in group)
            {
                var index = term.Find(text);
                if ((index >= 0) == term.Negative)
                {
                    accepted = false;
                    break;
                }
                if (!term.Negative)
                    first = Math.Min(first, index);
            }
            if (accepted)
                return first;
        }
        return -1;
    }

    internal static SearchTerms Parse(string text)
    {
        if (text.Length > 512 || text.Any(char.IsControl))
            throw new HistoryError("Use up to 512 printable query characters.");
        static HistoryError Invalid() => new("Use keywords, quoted phrases, AND, OR, NOT and optional trailing * on a word.");
        var groups = new List<Term[]>();
        var current = new List<Term>();
        var plain = true;
        var negate = false;
        var pending = true;
        var count = 0;
        for (var i = 0; i < text.Length;)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }

            var phrase = text[i] == '"';
            string value;
            if (phrase)
            {
                plain = false;
                var end = text.IndexOf('"', ++i);
                if (end <= i || end + 1 < text.Length && !char.IsWhiteSpace(text[end + 1]))
                    throw Invalid();
                value = text[i..end].Trim();
                i = end + 1;
            }
            else
            {
                var start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]))
                    i++;
                value = text[start..i];
            }
            if (!phrase && value is "AND" or "OR" or "NOT")
            {
                plain = false;
                if (pending)
                    throw Invalid();
                if (value == "OR")
                {
                    groups.Add(current.ToArray());
                    current.Clear();
                }
                negate = value == "NOT";
                pending = true;
                continue;
            }

            var prefix = !phrase && value.EndsWith('*');
            if (prefix)
            {
                value = value[..^1];
                plain = false;
            }
            if (value.Length == 0 || ++count > 12)
                throw Invalid();
            current.Add(new(value, negate, prefix));
            pending = negate = false;
        }
        if (pending)
            throw Invalid();
        groups.Add(current.ToArray());
        return new(groups.ToArray(), plain && count > 1);
    }
}
