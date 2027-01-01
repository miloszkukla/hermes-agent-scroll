using System.Text;

namespace Hermes.Context;

internal sealed partial class InlineReasoning
{
    // Copy uses a complete, bounded reply. Reuse the transcript filter's Markdown
    // and nesting state so a literal tag in an example stays part of that example.
    internal static string ForClipboard(string text)
    {
        if (!text.Contains('<')) return text;
        var filter = new InlineReasoning { _transcript = true };
        var visible = filter.Feed(text, clipboard: true);
        return filter._hidden.Count == 0 ? visible + filter.Finish() : visible;
    }

    private static readonly string[] CallNames =
    [
        "tool_call", "tool_calls", "tool_result", "function_call", "function_calls", "toolcall",
        "arg_key", "arg_value", "function", "calls", "invoke", "parameter"
    ];

    // Some providers leak the serialized call into visible content. Never parse
    // its arguments. The ordinary stream and saved replay are left untouched.
    private bool SkipCall(string text, ref int offset, StringBuilder visible)
    {
        int start = offset + 1;
        bool closing = start < text.Length && text[start] == '/';
        if (closing) start++;
        bool dsml = start < text.Length && text[start] is '|' or '｜';
        if (dsml)
        {
            while (start < text.Length && text[start] is '|' or '｜') start++;
            if (!text.AsSpan(start).StartsWith("DSML", StringComparison.OrdinalIgnoreCase)) return false;
            start += 4;
            if (start == text.Length || text[start] is not ('|' or '｜')) return false;
            while (start < text.Length && text[start] is '|' or '｜' or ' ' or '\t') start++;
        }

        int end = start;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is ':' or '.' or '-' or '_')) end++;
        var name = text.AsSpan(start, end - start);
        name = name[(name.LastIndexOf(':') + 1)..];
        int kind = 0;
        while (kind < CallNames.Length && !name.Equals(CallNames[kind], StringComparison.OrdinalIgnoreCase)) kind++;
        if (kind == CallNames.Length || !dsml && CallNames[kind] is "calls" or "invoke" or "parameter") return false;
        int key = Names.Length + kind;
        if (CallNames[kind] == "function")
        {
            if (closing && (!_hidden.TryPeek(out int top) || top != key)) return false;
            if (!closing)
            {
                var attributes = text.AsSpan(end);
                int boundary = attributes.IndexOfAny('<', '>');
                if (boundary >= 0) attributes = attributes[..boundary];
                if (!attributes.Contains("name", StringComparison.OrdinalIgnoreCase)) return false;
            }
        }

        // Scan once, respecting '>' inside a quoted attribute. A cut opening
        // tag or unterminated block hides the remainder of this reply only.
        char quote = '\0';
        for (; end < text.Length; end++)
        {
            char ch = text[end];
            if (quote != '\0')
            {
                if (ch == quote) quote = '\0';
            }
            else if (ch is '\'' or '"') quote = ch;
            else if (ch == '>') break;
        }
        if (closing)
        {
            if (_hidden.TryPeek(out int active) && active == key) _hidden.Pop();
            else if (_hidden.Count == 0 && CallNames[kind] is "arg_key" or "arg_value")
            {
                // A clipped argument can leave only its value and a closing
                // tag on a line. Remove that line's raw fragment, never a
                // preceding line or text already transformed by another tag.
                int previous = text.AsSpan(0, offset).LastIndexOfAny('<', '\n', '\r');
                if (previous < 0 || text[previous] != '<')
                    visible.Length -= Math.Min(visible.Length, offset - previous - 1);
            }
        }
        else if (end < text.Length && text[end - 1] != '/')
            Open(key, default);
        offset = end;
        return true;
    }
}
