using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Hermes.Tools;

/// <summary>File tools, skill resources and memory all check the selected root again after approval.</summary>
internal sealed partial class FileAccessPolicy
{
    private static readonly HashSet<string> Restricted = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".hg", ".svn", ".ssh", ".gnupg", ".aws", ".azure", ".kube", ".docker",
        ".hermes", ".codex", ".npmrc", ".pypirc", ".netrc", "_netrc", ".git-credentials",
        "auth.json", "credentials", "credentials.json", "secrets.json", "google_token.json",
        "google_client_secret.json", "google_oauth_pending.json", "id_ed25519", "id_rsa", "id_ecdsa",
        "id_dsa", ".bash_history", ".zsh_history", ".envrc", ".env"
    };

    private readonly string? _excluded;
    internal string Root { get; }

    internal FileAccessPolicy(string root, string? exclude = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!string.IsNullOrEmpty(exclude))
            _excluded = Path.TrimEndingDirectorySeparator(Path.GetFullPath(exclude));
    }

    private static bool Within(string root, string path, StringComparison comparison = StringComparison.Ordinal)
    {
        if (path.Equals(root, comparison))
            return true;
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, comparison);
    }

    internal bool Includes(string path) => Within(Root, path, StringComparison.OrdinalIgnoreCase);

    internal static bool UnsafeControl(char c) =>
        char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069';

    private static void RejectLink(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget is not null || file.Attributes != (FileAttributes)(-1) && file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new UnauthorizedAccessException("Links and reparse points are not available to file tools.");
    }

    internal static void RejectLinkedAncestors(string path)
    {
        for (var entry = new DirectoryInfo(path); entry != null; entry = entry.Parent)
            RejectLink(entry.FullName);
    }

    [GeneratedRegex(@"^(?:con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])(?:\..*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();

    internal static bool IsRestricted(string name) =>
        Restricted.Contains(name) || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".pem", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".key", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".p12", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(".hermes-tmp-", StringComparison.Ordinal) || name.Any(char.IsControl) ||
        OperatingSystem.IsWindows() && (name.Contains(':') || name.EndsWith('.') || name.EndsWith(' ') || DeviceName().IsMatch(name));

    internal string Resolve(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, Root));
        if (!Within(Root, full) || (_excluded != null && Within(_excluded, full, StringComparison.OrdinalIgnoreCase)))
            throw new UnauthorizedAccessException("Path is outside the selected folder or belongs to the active profile.");

        RejectLink(Root);
        var current = Root;
        if (full == Root)
            return full;
        foreach (var segment in full[Root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (IsRestricted(segment))
                throw new UnauthorizedAccessException("This path is protected.");
            current = Path.Combine(current, segment);
            RejectLink(current);
        }
        return full;
    }

    internal string Relative(string path) => Path.GetRelativePath(Root, path).Replace(Path.DirectorySeparatorChar, '/');

    // FileAttributes alone doesn't identify FIFOs on Unix. Reject them before an open can block.
    internal static bool IsRegular(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            const int AtCurrentDirectory = -100, NoFollow = 0x100, TypeAndLinks = 5;
            return LinuxStatX(AtCurrentDirectory, path, NoFollow, TypeAndLinks, out var info) == 0 &&
                   (info.Mode & 0xF000) == 0x8000 && info.Links == 1;
        }
        if (OperatingSystem.IsMacOS())
        {
            var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? DarwinStat64(path, out var info) : DarwinStat(path, out info);
            return result == 0 && (info.Mode & 0xF000) == 0x8000 && info.Links == 1;
        }
        if (OperatingSystem.IsWindows())
        {
            using var handle = WindowsFile(path, metadataOnly: true);
            return IsRegularWindowsFile(handle);
        }
        return File.Exists(path) && (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatX
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint Links;
        [FieldOffset(20)] internal uint Owner;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(80)] internal long Birth;
        [FieldOffset(88)] internal uint BirthNanos;
        [FieldOffset(112)] internal long Modified;
        [FieldOffset(120)] internal uint ModifiedNanos;
        [FieldOffset(136)] internal uint Major;
        [FieldOffset(140)] internal uint Minor;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacStat
    {
        [FieldOffset(0)] internal uint Device;
        [FieldOffset(4)] internal ushort Mode;
        [FieldOffset(6)] internal ushort Links;
        [FieldOffset(8)] internal ulong Inode;
        [FieldOffset(16)] internal uint Owner;
        [FieldOffset(48)] internal long Modified;
        [FieldOffset(56)] internal long ModifiedNanos;
    }

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int LinuxStatX(int dir, string path, int flags, uint mask, out StatX stat);

    [DllImport("libc", EntryPoint = "lstat$INODE64")]
    private static extern int DarwinStat64(string path, out MacStat stat);

    [DllImport("libc", EntryPoint = "lstat")]
    private static extern int DarwinStat(string path, out MacStat stat);

    internal byte[] ReadBytes(string path, int maxBytes)
    {
        var full = Resolve(path);
        if (!IsRegular(full))
            throw new IOException("A regular file without additional links is required. Check that the file exists.");
        if (SqlitePreview.IsDatabase(full))
            return ReadDatabase(full, maxBytes);
        if (SqlitePreview.IsSidecar(full))
            throw new InvalidDataException("SQLite sidecars cannot be read as standalone files.");
        using var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return ReadContents(file, maxBytes);
    }

    private static byte[] ReadContents(FileStream file, int maxBytes)
    {
        var length = file.CanSeek ? file.Length : -1;
        if (length < 0 || length > maxBytes)
            throw new IOException($"File exceeds the {maxBytes:N0}-byte limit or cannot be read as a regular file.");
        var data = new byte[checked((int)length)];
        file.ReadExactly(data);
        if (file.ReadByte() != -1)
            throw new IOException("File changed during the read. Try again.");
        return data;
    }

    internal string ReadText(string path, int maxBytes) => Decode(ReadBytes(path, maxBytes));

    internal static string Decode(ReadOnlySpan<byte> data) => Documents.PlainText.Decode(data);

    internal void WriteAtomic(string path, ReadOnlySpan<byte> content, bool replace, UnixFileMode? mode = null) =>
        WriteAtomic(path, content, replace, mode, null);

    internal FileStamp? WriteAtomic(string path, ReadOnlySpan<byte> content, bool replace, UnixFileMode? mode,
        Action? beforePublish)
    {
        if (beforePublish != null)
        {
            RejectLinkedAncestors(Root);
            _ = Stamp(Root, directory: true);
        }
        var full = Resolve(path);
        var parent = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(parent);
        var folder = beforePublish == null ? default : Stamp(Resolve(parent), directory: true);
        var target = beforePublish == null || !replace ? default : Stamp(full);
        if (beforePublish != null && replace && !OperatingSystem.IsWindows())
            mode ??= File.GetUnixFileMode(full);
        var temp = Path.Join(parent, ".hermes-tmp-" + Guid.NewGuid().ToString("N"));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        FileStamp? created = null, published = null;
        bool staged = false;
        try
        {
            using (var stream = new FileStream(temp, options))
            {
                staged = true;
                if (beforePublish != null)
                    created = Stamp(temp);
                stream.Write(content);
                stream.Flush(flushToDisk: true);
                if (!OperatingSystem.IsWindows() && mode.HasValue)
                    File.SetUnixFileMode(stream.SafeFileHandle, mode.Value & (UnixFileMode)0x1FF);
            }
            Resolve(full);
            if (replace)
            {
                if (!IsRegular(full))
                    throw new IOException("Refusing to overwrite a missing file, special file or link.");
                if (!OperatingSystem.IsWindows() && mode == null)
                    File.SetUnixFileMode(temp, File.GetUnixFileMode(full) & (UnixFileMode)0x1FF);
            }
            if (beforePublish != null)
            {
                published = Stamp(temp);
                beforePublish();
                if (!OwnStage())
                    throw new IOException("The staged file changed before publication.");
                if (replace && Stamp(Resolve(full)) != target)
                    throw new IOException("The destination changed before publication.");
            }
            File.Move(temp, full, overwrite: replace);
            staged = false;
            return published;
        }
        finally
        {
            if (staged && (beforePublish == null || OwnStage()))
                File.Delete(temp);
        }

        bool OwnStage()
        {
            try
            {
                RejectLinkedAncestors(Root);
                if (Stamp(Resolve(parent), directory: true) != folder || created == null) return false;
                var current = Stamp(temp);
                return current.Device == created.Value.Device && current.Number == created.Value.Number &&
                       (published == null || current == published);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
