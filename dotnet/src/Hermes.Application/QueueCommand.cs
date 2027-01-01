using System.Globalization;
using System.Text;

namespace Hermes.Application;

public enum QueueAction { Add, List, Edit, Remove, Move, Clear, Steer, Stop, Hold, Drain }

/// <summary>
/// Parse operator input without changing the queue. Text is literal, even if it starts with a slash.
/// Indices are one-based. Resolve them against the displayed queue and check item identity before a mutation.
/// Hold and Drain are native controls for pending work.
/// </summary>
public sealed record QueueCommand(QueueAction Action, string Text = "", int Index = 0, int Destination = 0)
{
    public const string Help = "/queue or /q [list | add TEXT | edit N TEXT | rm N | move A B | clear]\n" +
        "Use /q add TEXT for a literal prompt. Native controls are /q hold and /q drain.\n" +
        "/steer TEXT or /s TEXT   /stop";

    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>Recognize the full command word even when the arguments will fail validation.</summary>
    public static bool IsCommand(string? line) => Route(Word(line.AsSpan().TrimStart(), out _)) != null;

    public static QueueCommand Parse(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var command = Word(line.AsSpan().Trim(), out var arguments);
        return ParseCore(command, arguments);
    }

    public static QueueCommand Parse(string command, string? arguments)
    {
        ArgumentNullException.ThrowIfNull(command);
        return ParseCore(command.AsSpan().Trim(), arguments.AsSpan().Trim());
    }

    private static QueueAction? Route(ReadOnlySpan<char> command) => Keyword(command) switch
    {
        "/queue" or "/q" => QueueAction.Add,
        "/steer" or "/s" => QueueAction.Steer,
        "/stop" => QueueAction.Stop,
        _ => null
    };

    private static QueueCommand ParseCore(ReadOnlySpan<char> command, ReadOnlySpan<char> arguments)
    {
        switch (Route(command))
        {
            case QueueAction.Stop:
                if (!arguments.IsEmpty) throw new ArgumentException("Use /stop without arguments.");
                return new(QueueAction.Stop);
            case QueueAction.Steer:
                return Message(QueueAction.Steer, arguments);
            case QueueAction.Add:
                break;
            default:
                throw new ArgumentException("Choose /queue, /q, /steer, /s or /stop.");
        }

        if (arguments.IsEmpty) return new(QueueAction.List);
        // Main separates the management verb at a space. A pasted "rm\t1" is a prompt.
        // After the verb, positions and text may be separated by any whitespace.
        int space = arguments.IndexOf(' ');
        var verb = Keyword(space < 0 ? arguments : arguments[..space]);
        var rest = space < 0 ? default : arguments[(space + 1)..].TrimStart();
        if (verb == "add") return Message(QueueAction.Add, rest);
        QueueAction? action = verb switch
        {
            "list" or "ls" or "show" => QueueAction.List,
            "clear" => QueueAction.Clear,
            "hold" => QueueAction.Hold,
            "drain" => QueueAction.Drain,
            "edit" or "set" => QueueAction.Edit,
            "rm" or "remove" or "delete" or "del" or "pop" => QueueAction.Remove,
            "move" => QueueAction.Move,
            _ => null
        };
        if (action == null) return Message(QueueAction.Add, arguments);
        if (action is QueueAction.List or QueueAction.Clear or QueueAction.Hold or QueueAction.Drain)
            return rest.IsEmpty ? new(action.Value) : Message(QueueAction.Add, arguments);

        // Only a bare index verb or a numeric first operand addresses the queue.
        // "edit the config" remains a prompt. Malformed positions must never fall back to a prompt.
        var first = Word(rest, out var tail);
        if (!first.IsEmpty && !LooksNumeric(first)) return Message(QueueAction.Add, arguments);
        int index = Position(first, action.Value);
        return action switch
        {
            QueueAction.Edit => Message(QueueAction.Edit, tail, index),
            QueueAction.Move => new(QueueAction.Move, Index: index, Destination: Position(tail, QueueAction.Move)),
            QueueAction.Remove when tail.IsEmpty => new(QueueAction.Remove, Index: index),
            _ => throw new ArgumentException("Use /queue rm N with one item number.")
        };
    }

    private static QueueCommand Message(QueueAction action, ReadOnlySpan<char> text, int index = 0)
    {
        if (text.IsEmpty)
            throw new ArgumentException(action switch
            {
                QueueAction.Steer => "Use /steer TEXT or /s TEXT.",
                QueueAction.Edit => "Use /queue edit N TEXT.",
                _ => "Use /queue add TEXT."
            });

        bool steer = action == QueueAction.Steer;
        if (text.Length > (steer ? 262_144 : 128 * 1024) || text.Contains('\0'))
            throw InvalidText();
        try
        {
            int bytes = Utf8.GetByteCount(text);
            if (!steer && bytes > 128 * 1024) throw InvalidText();
        }
        catch (EncoderFallbackException) { throw InvalidText(); }
        return new(action, text.ToString(), index);

        ArgumentException InvalidText() => new(steer
            ? "Choose valid steering text up to 262144 characters without NUL."
            : "Choose valid queue text up to 128 KiB without NUL.");
    }

    private static int Position(ReadOnlySpan<char> value, QueueAction action)
    {
        if (value.Length is < 1 or > 6 || value.ContainsAnyExceptInRange('0', '9') ||
            !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index < 1)
        {
            string usage = action switch
            {
                QueueAction.Edit => "/queue edit N TEXT",
                QueueAction.Move => "/queue move A B",
                _ => "/queue rm N"
            };
            throw new ArgumentException($"Use {usage} with positive positions of one to six ASCII digits.");
        }
        return index;
    }

    private static bool LooksNumeric(ReadOnlySpan<char> token)
    {
        if (token[0] is '+' or '-' or '−') token = token[1..];
        bool number = false;
        foreach (Rune rune in token.EnumerateRunes())
        {
            if (Rune.IsNumber(rune)) number = true;
            else if (rune.Value is not ('.' or ',' or '_')) return false;
        }
        return number;
    }

    private static string Keyword(ReadOnlySpan<char> token) =>
        token.Length <= 6 ? token.ToString().ToLowerInvariant() : "";

    private static ReadOnlySpan<char> Word(ReadOnlySpan<char> input, out ReadOnlySpan<char> rest)
    {
        int end = 0;
        while (end < input.Length && !char.IsWhiteSpace(input[end])) end++;
        rest = input[end..].TrimStart();
        return input[..end];
    }
}
