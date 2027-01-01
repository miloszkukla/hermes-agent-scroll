using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Hermes.Application;

public enum LoopAction { Show, Start, Pause, Resume, Stop, Help }

/// <summary>Parse the arguments after /loop without starting a turn. A null interval selects self-paced wakeups.</summary>
public sealed record LoopCommand(LoopAction Action, string Prompt = "", int? IntervalSeconds = null,
    int Times = LoopCommand.DefaultTimes, bool Later = false, string? Until = null)
{
    public const int DefaultTimes = 5;
    public const string Help = "/loop [[every] INTERVAL] PROMPT [--later] [--times N] [--until CONDITION]\n" +
        "/loop status   /loop pause   /loop resume   /loop stop\n" +
        "Use 30s to 1d (5m, 1h30m, 1.5h) or omit the interval for self-paced checks. " +
        "Choose 1–100 ticks, default 5. Use --later to wait before the first tick. " +
        "Use /loop -- TEXT for a literal prompt.";

    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Words = new(@"\S+", Options);
    private static readonly Regex Compound = new(@"\A(?:([0-9]+)h)?(?:([0-9]+)m)?(?:([0-9]+)s)?\z",
        Options | RegexOptions.IgnoreCase);
    private static readonly Regex Unit = new(
        @"\A([0-9]+(?:\.[0-9]+)?)(s|secs?|seconds?|m|mins?|minutes?|h|hrs?|hours?|d|days?)\z",
        Options | RegexOptions.IgnoreCase);
    private static readonly Regex LooksTimed = new(@"\A[+]?[.,]?\d[\d.,]*[a-zA-Z:]", Options);

    private static LoopAction? Control(string value) => value.ToLowerInvariant() switch
    {
        "" or "show" or "status" => LoopAction.Show,
        "pause" => LoopAction.Pause,
        "resume" => LoopAction.Resume,
        "stop" or "clear" or "cancel" or "off" => LoopAction.Stop,
        "help" or "--help" or "-h" => LoopAction.Help,
        _ => null
    };

    private static ArgumentException InvalidInterval() =>
        new("Use one interval from 30s to 1d, such as 5m or 1h30m. Use /loop -- TEXT for a literal prompt.");

    private static int? Interval(string token, bool required)
    {
        static int Part(Group group) => !group.Success ? 0 :
            int.TryParse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int part) && part <= 86_400
                ? part : throw InvalidInterval();

        decimal seconds;
        var compound = Compound.Match(token);
        if (compound.Success)
            seconds = Part(compound.Groups[1]) * 3600 + Part(compound.Groups[2]) * 60 + Part(compound.Groups[3]);
        else if (Unit.Match(token) is { Success: true } unit)
        {
            var number = unit.Groups[1].ValueSpan;
            if (!decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
                    out decimal amount) || amount > 86_400)
                throw InvalidInterval();
            seconds = amount * (char.ToLowerInvariant(unit.Groups[2].ValueSpan[0]) switch
            {
                'd' => 86_400, 'h' => 3600, 'm' => 60, _ => 1
            });
        }
        else if (required || LooksTimed.IsMatch(token)) throw InvalidInterval();
        else return null; // A bare leading number in "3 things to check" is part of the task.
        return seconds is >= 30 and <= 86_400 ? (int)seconds : throw InvalidInterval();
    }

    private static string Readable(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        string text = argument.Replace("\r\n", "\n", StringComparison.Ordinal);
        for (int i = 0; i < text.Length;)
        {
            if (!Rune.TryGetRuneAt(text, i, out var rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format ||
                Rune.IsControl(rune) && rune.Value is not ('\n' or '\t'))
                throw new ArgumentException("Use readable text without hidden control characters.");
            i += rune.Utf16SequenceLength;
        }
        return text.Trim();
    }

    public static LoopCommand Parse(string argument)
    {
        string text = Readable(argument);
        if (Control(text) is { } action) return new(action);

        var prompt = new StringBuilder();
        StringBuilder? until = null;
        int? interval = null, times = null;
        bool later = false, every = false;
        int previous = -1;
        for (var word = Words.Match(text); word.Success; word = word.NextMatch())
        {
            var token = word.Value;
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                previous = -1;
                switch (token)
                {
                    case "--" when !every:
                        string literal = text[(word.Index + word.Length)..].Trim();
                        if (literal.Length == 0) throw new ArgumentException("Provide text after --.");
                        Add(literal, word.Index);
                        return Result();
                    case "--later" when !later:
                        later = true;
                        continue;
                    case "--times" when times == null:
                        word = word.NextMatch();
                        if (!word.Success || !int.TryParse(word.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture,
                                out int count) || count is < 1 or > 100)
                            throw new ArgumentException("Choose a loop budget of 1–100 ticks with --times N.");
                        times = count;
                        continue;
                    case "--until" when until == null && prompt.Length > 0:
                        until = new();
                        continue;
                    case "--forever":
                        throw new ArgumentException("Loops require a finite budget. Use --times N with 1–100 ticks.");
                    default:
                        throw new ArgumentException("Check the loop options. Supply each option at most once.\n" + Help);
                }
            }

            if (prompt.Length == 0 && interval == null)
            {
                if (!every && token.Equals("every", StringComparison.OrdinalIgnoreCase))
                {
                    every = true;
                    continue;
                }
                interval = Interval(token, every);
                every = false;
                if (interval != null) continue;
                if (Control(token) != null)
                    throw new ArgumentException("Loop controls take no arguments. Use /loop -- TEXT for a literal prompt.\n" + Help);
            }
            if (prompt.Length == 0 && token.StartsWith('-'))
                throw new ArgumentException("Unknown loop option. Use /loop -- TEXT for a literal prompt.\n" + Help);
            Add(token, word.Index);
            previous = word.Index + word.Length;
        }
        if (every) throw InvalidInterval();
        return Result();

        void Add(string value, int start)
        {
            var field = until ?? prompt;
            // Keep the user's original tabs, newlines and spacing inside each span.
            if (previous >= 0) field.Append(text, previous, start - previous);
            else if (field.Length > 0) field.Append(' ');
            field.Append(value);
        }

        LoopCommand Result()
        {
            if (prompt.Length is < 1 or > 4_000)
                throw new ArgumentException("Provide a loop prompt of 1–4,000 characters.");
            if (until?.Length is < 1 or > 4_000)
                throw new ArgumentException("Provide a stop condition of 1–4,000 characters after --until.");
            return new(LoopAction.Start, prompt.ToString(), interval, times ?? DefaultTimes, later, until?.ToString());
        }
    }
}
