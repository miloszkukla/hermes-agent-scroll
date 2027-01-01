namespace Hermes.Context;

/// <summary>Recognize automatic user-role rows in derived views. These markers never grant authority.</summary>
public static class StandingGoalPrompt
{
    public const string Start = "[Starting your standing goal]";
    public const string Recovery = "[Recovering your standing goal]";
    private const string Continuing = "[Continuing toward your standing goal";
    public const string Continuation = Continuing + "]";
    public const string Wakeup = "[/loop wakeup #";

    public static bool IsAutomatic(string content)
    {
        // Imported main-branch rows can have a leading timestamp or a quality-gate suffix.
        var opening = content.AsSpan(0, Math.Min(content.Length, 200)).TrimStart();
        if (Header(opening)) return true;
        if (opening.IsEmpty || opening[0] != '[') return false;
        int end = opening.IndexOf(']');
        return end > 0 && opening[..end].ContainsAnyInRange('0', '9') && Header(opening[(end + 1)..].TrimStart());
    }

    private static bool Header(ReadOnlySpan<char> opening) =>
        opening.StartsWith(Start, StringComparison.Ordinal) || opening.StartsWith(Recovery, StringComparison.Ordinal) ||
        opening.StartsWith(Continuing, StringComparison.Ordinal) || opening.StartsWith(Wakeup, StringComparison.Ordinal);
}
