namespace Hermes.Context;

/// <summary>Separate human text from an attached payload for display and derived views. Never proof of approval.</summary>
public static class AttachedContext
{
    public const string Header = "--- Attached Context ---\n";
    public const string Marker = "\n\n" + Header;
    private const string WindowsMarker = "\r\n\r\n--- Attached Context ---\r\n";

    public static bool IsExpanded(string text) => Boundary(text) >= 0;

    public static string Original(string text)
    {
        int end = Boundary(text);
        return end < 0 ? text : text[..end];
    }

    private static int Boundary(string text)
    {
        int unix = text.IndexOf(Marker, StringComparison.Ordinal);
        int windows = text.IndexOf(WindowsMarker, StringComparison.Ordinal);
        return unix < 0 ? windows : windows < 0 ? unix : Math.Min(unix, windows);
    }
}
