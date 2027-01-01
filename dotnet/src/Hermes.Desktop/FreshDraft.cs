using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hermes.Application;

namespace Hermes.Desktop;

/// <summary>Bind the new-chat text to its chosen folder, separately from the profile's default.</summary>
internal static class FreshDraft
{
    private sealed record Binding(string Digest, string? Workspace);
    private static string PathFor(Profile profile) => Path.Combine(profile.Home, "draft-workspace.json");
    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static string? ReadLocation(Profile profile, string text)
    {
        if (text.Length == 0) return null;
        var file = new FileInfo(PathFor(profile));
        if (file.LinkTarget != null || !file.Exists || file.Length > 128 * 1024) return null;
        try
        {
            var value = JsonSerializer.Deserialize<Binding>(File.ReadAllText(file.FullName));
            // An older draft, an interrupted save or a standalone copy has no verified workspace.
            return value?.Digest == Digest(text) ? value.Workspace : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private static FileStream Lock(Profile profile)
    {
        var path = Path.Combine(profile.Home, "draft.lock");
        if (new FileInfo(path).LinkTarget != null) throw new IOException("Cannot lock this draft.");
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    internal static void Save(Profile profile, string text, string? workspace, string? expected)
    {
        if (Encoding.UTF8.GetByteCount(text) > 4 * 1024 * 1024)
            throw new IOException("Shorten this draft to 4 MiB or less before closing.");
        using var lease = Lock(profile);
        string previous = profile.ReadDraft();
        if (previous != expected && text.Length == 0) return;
        if (previous.Length > 0 && previous != expected && previous != text)
            throw new IOException("Another window has a different draft. Send this message, or copy it and clear this composer to keep the other draft.");
        if (text.Length == 0)
        {
            File.Delete(profile.DraftPath);
            File.Delete(PathFor(profile));
            return;
        }
        Profile.WriteAtomic(profile.DraftPath, text);
        Profile.WriteAtomic(PathFor(profile), JsonSerializer.Serialize(new Binding(Digest(text), workspace)));
    }

    internal static void Retire(Profile profile, string? expected)
    {
        using var lease = Lock(profile);
        if (profile.ReadDraft() != expected) return;
        File.Delete(profile.DraftPath);
        File.Delete(PathFor(profile));
    }
}
