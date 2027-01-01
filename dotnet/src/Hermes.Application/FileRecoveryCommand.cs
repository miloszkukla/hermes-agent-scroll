using System.Diagnostics.CodeAnalysis;
using System.Text;
using Hermes.Tools;

namespace Hermes.Application;

public enum FileRecoveryAction { Retain, List, Compare, Save, Forget }

public sealed record FileRecoveryCommand(FileRecoveryAction Action, string Id, string Path)
{
    public const string Hint = "Use file recovery directly in an idle private chat with no queued turns. Nothing was sent or changed.";
    public const string Usage = "Use /retain-version CHECKPOINT PATH, /retained, /compare-retained ID, /save-retained ID --as NEW_PATH or /forget-retained ID.";

    public static bool Matches(ReadOnlySpan<char> text)
    {
        text = text.TrimStart();
        int at = 0;
        while (at < text.Length && !char.IsWhiteSpace(text[at])) at++;
        var word = text[..at];
        return word.Equals("/retain-version", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("/retained", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("/compare-retained", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("/save-retained", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("/forget-retained", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryParse(string text, [NotNullWhen(true)] out FileRecoveryCommand? command)
    {
        command = null;
        if (!Matches(text)) return false;
        if (text.Length > 2048 || text.Any(FileAccessPolicy.UnsafeControl)) throw new ArgumentException(Usage);
        var parts = text.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1 && parts[0].Equals("/retained", StringComparison.OrdinalIgnoreCase))
        {
            command = new(FileRecoveryAction.List, "", "");
            return true;
        }
        if (parts.Length < 2 || !Guid.TryParseExact(parts[1], "N", out var id) || id.ToString("N") != parts[1])
            throw new ArgumentException(Usage);
        command = parts[0].ToLowerInvariant() switch
        {
            "/retain-version" when parts.Length == 3 => new(FileRecoveryAction.Retain, parts[1], ReadPath(parts[2])),
            "/compare-retained" when parts.Length == 2 => new(FileRecoveryAction.Compare, parts[1], ""),
            "/save-retained" when parts.Length == 3 && parts[2].StartsWith("--as ", StringComparison.Ordinal) =>
                new(FileRecoveryAction.Save, parts[1], ReadPath(parts[2][5..].TrimStart(' '))),
            "/forget-retained" when parts.Length == 2 => new(FileRecoveryAction.Forget, parts[1], ""),
            _ => throw new ArgumentException(Usage)
        };
        return true;
    }

    private static string ReadPath(string value)
    {
        if (value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0]) value = value[1..^1];
        if (value.Contains('"') || value.StartsWith('\'') || value.EndsWith('\'') ||
            value.StartsWith("--", StringComparison.Ordinal) || value.Contains(" --as ", StringComparison.Ordinal))
            throw new ArgumentException(Usage);
        ValidatePath(value);
        return value;
    }

    internal static void ValidatePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim() || Encoding.UTF8.GetByteCount(value) > 1024 ||
            System.IO.Path.IsPathRooted(value) || value.Any(FileAccessPolicy.UnsafeControl) ||
            value.Split(['/', '\\']).Any(part => part is "." or ".." or "" || FileAccessPolicy.IsRestricted(part)))
            throw new ArgumentException("Choose a short relative file path within the selected workspace.");
    }
}
