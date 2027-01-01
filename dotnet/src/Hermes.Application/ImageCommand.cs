using System.Globalization;
using System.Text;
using Hermes.Core;
using Hermes.Images;
using Hermes.Tools;

namespace Hermes.Application;

internal sealed record ImageAttachment(ChatAttachment File, int Width, int Height, int Bytes)
{
    internal string Description => $"{File.Name}   ·   {Width} × {Height}   ·   {Bytes:N0} bytes";

    public override string ToString() => Description;
}

internal static class ImageCommand
{
    internal const string Usage = "Use /image PATH with one local image. Quote paths containing spaces.";
    internal const string Hint = "Use /image directly in an idle private chat with a selected local workspace. Nothing was sent.";

    internal static bool Matches(ReadOnlySpan<char> text)
    {
        text = text.TrimStart();
        return text.StartsWith("/image", StringComparison.OrdinalIgnoreCase) &&
            (text.Length == 6 || char.IsWhiteSpace(text[6]));
    }

    internal static string Parse(string command)
    {
        if (command.Length > 2056 || !Matches(command) || WorkspaceReferences.HasHiddenControls(command) ||
            command.Any(char.IsControl) || command.EnumerateRunes().Any(r =>
                r == Rune.ReplacementChar || Rune.GetUnicodeCategory(r) == UnicodeCategory.Format))
            throw new ArgumentException(Usage);

        var text = command.Trim()[6..].TrimStart();
        string path;
        if (text.Length >= 2 && text[0] is '"' or '\'')
        {
            if (text[^1] != text[0] || text.AsSpan(1, text.Length - 2).Contains(text[0]))
                throw new ArgumentException(Usage);
            path = text[1..^1];
        }
        else
        {
            var value = new StringBuilder();
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] == ' ') i++;
                else if (char.IsWhiteSpace(text[i]) || text[i] is '"' or '\'') throw new ArgumentException(Usage);
                value.Append(text[i]);
            }
            path = value.ToString();
        }

        if (OperatingSystem.IsWindows()) path = path.Replace('\\', '/');
        if (path.Length == 0 || path != path.Trim() || path.StartsWith("//", StringComparison.Ordinal) ||
            path.Contains('\\') || path.Contains('~') || path.Contains('"') ||
            path.Contains(':') && !(OperatingSystem.IsWindows() && path.Length > 3 && char.IsAsciiLetter(path[0]) &&
                path[1] == ':' && path[2] == '/' && !path.AsSpan(2).Contains(':')))
            throw new ArgumentException(Usage);
        return path;
    }
}

public sealed partial class AgentHost
{
    // An explicit operator selection only. This returns detached pixels and never starts a chat or a tool.
    internal Task<ImageAttachment> ReadWorkspaceImageAsync(string? sessionId, string command, string? workspace,
        CancellationToken token = default) => Task.Run(() =>
    {
        var path = ImageCommand.Parse(command);
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(workspace) || !Path.IsPathFullyQualified(workspace) ||
                sessionId != null && (Store.Get(sessionId) is not { ApiManaged: false, Archived: false } row ||
                    row.Workspace != workspace || ChatInUse(sessionId)))
                throw new InvalidOperationException(ImageCommand.Hint);
        }

        Check();
        ImageAttachment result;
        try
        {
            result = ReferenceReader(sessionId, workspace, token).ReadImage(path);
        }
        catch (Exception ex) when (WorkspaceReferences.FileFailure(ex) || ex is InvalidDataException)
        {
            // Path and decoder errors may contain private paths or untrusted metadata.
            throw new InvalidDataException("Choose a static PNG, JPEG, GIF or WebP up to 5 MiB in this workspace. " +
                "Protected, ignored or linked files cannot be attached.");
        }
        Check();
        return result;
    }, token);
}

public static partial class WorkspaceReferences
{
    internal sealed partial class Reader
    {
        internal ImageAttachment ReadImage(string raw)
        {
            string root = _scope.Root.Replace(Path.DirectorySeparatorChar, '/');
            var prefix = root.EndsWith('/') ? root : root + "/";
            if (raw.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                raw = raw[prefix.Length..];

            var expected = Path.GetExtension(raw).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpeg" or ".jpg" => "image/jpeg",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                _ => throw InvalidPath()
            };

            // Hold the original directory chain and regular file, then verify both and the exact bytes
            // after decoding. Absolute paths are reduced to the same policy as relative @file references.
            using var pins = new WorktreePins(_token);
            pins.BindRoot(_scope.Root);
            string path = Resolve(raw, folder: false);
            pins.BindRoot(Path.GetDirectoryName(path)!);
            var bytes = pins.File(path, Attachments.MaxFileBytes) ?? throw InvalidPath();
            if (Attachments.MediaType(bytes) != expected) throw InvalidPath();
            var decoded = ImagePayload.DecodeAttachment(bytes, _token);
            if (decoded.Png.Length > Attachments.MaxFileBytes) throw InvalidPath();
            pins.Verify();
            _rules.Clear();
            _ruleCount = 0;
            if (Resolve(raw, folder: false) != path) throw InvalidPath();
            var name = Path.ChangeExtension(Path.GetFileName(path), ".png");
            var file = new ChatAttachment(name, "image/png", Convert.ToBase64String(decoded.Png));
            return new(file, decoded.Width, decoded.Height, decoded.Png.Length);
        }
    }
}
