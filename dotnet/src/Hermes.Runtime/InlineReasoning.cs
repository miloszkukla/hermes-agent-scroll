using System.Text;

namespace Hermes.Runtime;

/// <summary>One streaming Chat Completions reply. Only provider text passes through this filter.</summary>
internal sealed class InlineReasoning
{
    private static readonly string[] Names =
    [
        "think", "thinking", "reasoning", "thought", "reasoning_scratchpad", "mm:think", "思考", "反思", "推理", "推敲"
    ];
    private static readonly string[] Tags = [.. Names.Select(n => "<" + n + ">"), .. Names.Select(n => "</" + n + ">")];
    private readonly char[] _prefix = new char[Tags.Max(t => t.Length)];
    private readonly Stack<int> _hidden = [];
    private int _length;
    private bool _discard;
    private StringBuilder? _mention;
    private bool _afterOpen;

    private bool _lineStart = true, _quoteLine, _escaped, _markAtStart;
    private char _quote, _mark, _fence, _last;
    private int _run, _inlineTicks, _fenceSize;

    internal string Feed(string text)
    {
        if (_discard || text.Length == 0) return "";
        var result = new StringBuilder(Math.Min(1024, text.Length));
        foreach (char ch in text)
        {
            if (_discard) break;
            if (_length != 0 && ContinueTag(ch)) continue;
            if (_length != 0)
            {
                // A possible tag was ordinary text. Reconsider the mismatching character, e.g. a second '<'.
                for (int i = 0; i < _length; i++) Character(_prefix[i], result);
                _length = 0;
            }
            if (_run != 0 && ch != _mark) EndMarks();
            if (ch == '<' && (_hidden.Count != 0 || !Literal))
            {
                _mention = null;
                _prefix[_length++] = ch;
            }
            else
                Character(ch, result);
        }
        return result.ToString();
    }

    internal string Finish()
    {
        if (_discard) return "";
        if (_hidden.Count == 0) return new string(_prefix, 0, _length);
        // Keep a short, unpaired mid-sentence mention such as "Use the <think> element".
        // A block at a line boundary stays private even when the stream never supplied its closer.
        return _mention?.Append(_prefix, 0, _length).ToString() ?? "";
    }

    private bool ContinueTag(char ch)
    {
        _prefix[_length] = ch;
        var probe = _prefix.AsSpan(0, _length + 1);
        for (int i = 0; i < Tags.Length; i++)
        {
            string tag = Tags[i];
            if (!tag.AsSpan().StartsWith(probe, StringComparison.OrdinalIgnoreCase)) continue;
            if (tag.Length == probe.Length)
            {
                if (i < Names.Length) Open(i, probe);
                else if (_hidden.TryPeek(out int active) && active == i - Names.Length)
                {
                    _hidden.Pop();
                    _mention = null;
                }
                _length = 0;
            }
            else
                _length++;
            return true;
        }
        return false;
    }

    private void Open(int index, ReadOnlySpan<char> tag)
    {
        if (_hidden.Count == 32)
        {
            _discard = true;
            return;
        }
        _mention = _hidden.Count == 0 && !_lineStart && char.IsWhiteSpace(_last)
            ? new StringBuilder().Append(tag) : null;
        _afterOpen = true;
        _hidden.Push(index);
    }

    private bool Literal => _escaped || _quoteLine || _quote != 0 || _fence != 0 || _inlineTicks != 0;

    private void Character(char ch, StringBuilder output)
    {
        if (_hidden.Count != 0)
        {
            if (_mention != null)
            {
                if (_mention.Length >= 512 || ch is '\n' or '\r' || _afterOpen && !char.IsWhiteSpace(ch))
                    _mention = null;
                else
                    _mention.Append(ch);
                _afterOpen = false;
            }
            return;
        }

        output.Append(ch);
        if (ch is '\n' or '\r')
        {
            _lineStart = true;
            _escaped = _quoteLine = false;
            _quote = '\0';
        }
        else
        {
            if (_run != 0)
                _run++;
            else if (!_escaped && !_quoteLine && _quote == 0 &&
                (_fence != 0 ? _lineStart && ch == _fence : ch == '`' || ch == '~' && _lineStart && _inlineTicks == 0))
            {
                _run = 1;
                _mark = ch;
                _markAtStart = _lineStart;
            }
            else if (!_escaped && _inlineTicks == 0 && _fence == 0)
            {
                if (_quote != 0 && ch == _quote)
                    _quote = '\0';
                else if (_quote == 0 && _lineStart && ch == '>')
                    _quoteLine = true;
                else if (_quote == 0 && (_lineStart || char.IsWhiteSpace(_last) || _last is '(' or '[' or '=' or ':'))
                    _quote = ch switch { '"' or '\'' => ch, '“' => '”', '‘' => '’', '«' => '»', _ => '\0' };
            }
            if (!char.IsWhiteSpace(ch)) _lineStart = false;
            _escaped = ch == '\\' && !_escaped;
        }
        _last = ch;
    }

    private void EndMarks()
    {
        if (_fence != 0)
        {
            if (_run >= _fenceSize) _fence = '\0';
        }
        else if (_inlineTicks != 0)
        {
            if (_run == _inlineTicks) _inlineTicks = 0;
        }
        else if (_markAtStart && _run >= 3)
        {
            _fence = _mark;
            _fenceSize = _run;
        }
        else if (_mark == '`')
            _inlineTicks = _run;
        _run = 0;
    }
}
