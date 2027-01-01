using System.Globalization;
using System.Text;

namespace Hermes.Cli;

internal sealed class TerminalMcpInputException : Exception;

internal sealed class TerminalMcpScreen(TextWriter terminal, TerminalPaste keys, ITerminalMcpFixture? fixture,
    CancellationToken lifetime) : TerminalReviewScreen(terminal, keys, fixture, lifetime, "MCP", "MCP",
    "Enlarge the terminal to at least 72 columns and 14 rows, or use the desktop MCP manager.")
{
    internal async Task<int[]?> ChooseAsync(string text, string prompt, int count, bool multiple, CancellationToken token)
    {
        int[]? answer = null;
        bool chosen = await PresentAsync(text, token, async ct =>
        {
            Terminal.WriteLine(prompt);
            Terminal.Flush();
            answer = await NumbersAsync(count, multiple, ct);
            return answer != null;
        }, reserve: multiple ? 9 : 6);
        return chosen ? answer : null;
    }

    private async Task<int[]?> NumbersAsync(int count, bool multiple, CancellationToken token)
    {
        // At most 96 two-digit positions and the separating commas. Keep every accepted digit visible.
        int limit = multiple ? 287 : 2;
        var line = new StringBuilder();
        bool invalid = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Check();
            if (!Keys.TryRead(out var key))
            {
                await Task.Delay(25, token);
                continue;
            }
            if (key.Paste != null || key.Key == ConsoleKey.Escape ||
                key.Key is ConsoleKey.C or ConsoleKey.D && key.Modifiers.HasFlag(ConsoleModifiers.Control))
                return null;
            if (key.Key == ConsoleKey.Enter || key.KeyChar is '\r' or '\n')
                return invalid ? throw new TerminalMcpInputException() : Parse(line.ToString(), count, multiple);
            if (invalid) continue;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (line.Length == 0) continue;
                line.Length--;
                Terminal.Write("\b \b");
            }
            else if (line.Length < limit && (char.IsAsciiDigit(key.KeyChar) || multiple && key.KeyChar == ',') &&
                (key.Modifiers & (ConsoleModifiers.Alt | ConsoleModifiers.Control)) == 0)
            {
                line.Append(key.KeyChar);
                Terminal.Write(key.KeyChar);
            }
            else invalid = true;
            Terminal.Flush();
        }
    }

    internal static int[]? Parse(string text, int count, bool multiple)
    {
        if (text == "") return null;
        if (multiple && text == "0") return [];
        var numbers = text.Split(',');
        if (numbers.Length > count || !multiple && numbers.Length != 1) throw new TerminalMcpInputException();
        var result = new HashSet<int>();
        foreach (var item in numbers)
        {
            if (item.Length is < 1 or > 2 || item[0] == '0' || !item.All(char.IsAsciiDigit) ||
                !int.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                index > count || !result.Add(index - 1))
                throw new TerminalMcpInputException();
        }
        return result.Order().ToArray();
    }
}
