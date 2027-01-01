using System.Globalization;
using System.Text;
using Hermes.Context;

namespace Hermes.Application;

public enum BackgroundAction { Run, Review, List, Show, Stop }

public sealed record BackgroundCommand(BackgroundAction Action, string Value = "")
{
    public const string Usage = "Use /bg TEXT, /bg --list, /bg --show ID, /bg --stop ID or /review [FOCUS]. " +
        "Use /bg -- TEXT for a literal prompt beginning with --.";

    public static bool IsCommand(string command) => command is "/bg" or "/background" or "/review";

    private static bool Hidden(Rune rune) => Rune.IsControl(rune) ||
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 256 } &&
        !id.EnumerateRunes().Any(rune => Rune.IsWhiteSpace(rune) || Hidden(rune) || rune == Rune.ReplacementChar);

    private static bool ValidNote(string text) => text.Length <= 4000 && Encoding.UTF8.GetByteCount(text) <= 8192 &&
        !text.EnumerateRunes().Any(rune => rune == Rune.ReplacementChar || Hidden(rune) && rune.Value is not ('\n' or '\t'));

    public static BackgroundCommand Parse(string command, string argument)
    {
        if (!IsCommand(command)) throw new ArgumentException(Usage);
        bool review = command == "/review";
        string text = argument.Trim();
        if (text.StartsWith("--", StringComparison.Ordinal))
        {
            string[] parts = text.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts[0] == "--" && parts.Length == 2) text = parts[1];
            else if (!review && parts is ["--list"]) return new(BackgroundAction.List);
            else if (!review && parts is ["--show" or "--stop", var id] && ValidId(id))
                return new(parts[0] == "--show" ? BackgroundAction.Show : BackgroundAction.Stop, id);
            else throw new ArgumentException(Usage);
        }
        if (!review && text.Length == 0) throw new ArgumentException(Usage);
        if (GoalCommand.IsContractControl(text))
            throw new ArgumentException("Review a goal contract directly in a private chat.");
        if (!ValidNote(text))
            throw new ArgumentException("Use plain text up to 4,000 characters and 8,192 UTF-8 bytes.");
        if (WorkspaceReferences.HasReferences(text) || AttachedContext.IsExpanded(text))
            throw new ArgumentException("Background prompts accept text only. Send file references in a reviewed main turn.");
        return new(review ? BackgroundAction.Review : BackgroundAction.Run, text);
    }
}
