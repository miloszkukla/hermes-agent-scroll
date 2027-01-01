using System.Security.Cryptography;
using System.Text;

namespace Hermes.Tools;

internal static class LibraryIdentity
{
    private const int MaxMissingParents = 1024;

    internal static int CountMissingParents(FileAccessPolicy profile, string path)
    {
        FileAccessPolicy.RejectLinkedAncestors(profile.Root);
        var parent = Parent(profile.Resolve(path));
        int count = 0;
        while (!Exists(parent))
        {
            if (++count > MaxMissingParents) throw new InvalidDataException("Too many missing parent directories.");
            parent = Parent(parent);
        }
        FileAccessPolicy.Stamp(parent, directory: true);
        return count;
    }

    internal static bool ValidCounts(LibraryPlan plan)
    {
        bool missing = false;
        var counts = plan.MissingParents;
        if (counts != null && counts.Length != plan.Files.Length) return false;
        for (int i = 0; i < plan.Files.Length; i++)
        {
            if (plan.Files[i] == null) return false;
            if (plan.Files[i].Before == null) missing = true;
            else if (counts?[i] is > 0) return false;
            if (counts?[i] is < 0 or > MaxMissingParents) return false;
        }
        // A pre-fix proposal for an absent file cannot establish which parents were reviewed.
        return missing == (counts != null);
    }

    private static string Parent(string path) =>
        Path.GetDirectoryName(path) ?? throw new InvalidDataException("Invalid library parent.");

    // A digest adds physical identity to the separately checked before-images. Never store
    // absolute paths. Missing targets may gain ordinary parent folders when a sibling is approved.
    internal static string Capture(FileAccessPolicy profile, IEnumerable<string> relativePaths,
        IEnumerable<string>? directories = null, int[]? missingParents = null, string? reviewed = null)
    {
        FileAccessPolicy.RejectLinkedAncestors(profile.Root);
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        writer.Write(profile.Root); // Bind an absent target to its profile even before the first save.
        var folders = new HashSet<string>(StringComparer.Ordinal);
        var paths = relativePaths.ToArray();
        if (missingParents != null && missingParents.Length != paths.Length)
            throw new InvalidDataException("Invalid library directory counts.");
        bool bindBirth = false;
        bool offline = false;
        foreach (int i in Enumerable.Range(0, paths.Length).OrderBy(index => paths[index], StringComparer.Ordinal))
        {
            string path = paths[i];
            var full = profile.Resolve(path);
            if (profile.Relative(full) != path)
                throw new InvalidDataException("A library target must have a canonical relative path.");
            writer.Write(path);
            if (!Exists(full))
            {
                writer.Write(false);
                int count = missingParents?[i] ?? CountMissingParents(profile, path);
                if (count is < 0 or > MaxMissingParents)
                    throw new InvalidDataException("Invalid library directory count.");
                writer.Write(count);
                // A live profile can never issue a receipt that skips its own root. Offline
                // staging may precede the entire profile. Reuse only its exact prior receipt
                // after the lease or an independent proposal has initialized that profile.
                if (count > path.Count(c => c == '/'))
                {
                    if (reviewed == null && Exists(profile.Root))
                        throw new InvalidDataException("Cannot skip an existing profile folder.");
                    offline = true;
                }
                bindBirth = true;
                string parent = Parent(full);
                // Skip only folders absent at review. New ordinary descendants are allowed.
                // Preserve the first existing ancestor even when the profile itself was new.
                for (int level = 0; level < count; level++)
                {
                    if (Exists(parent)) FileAccessPolicy.Stamp(parent, directory: true);
                    parent = Parent(parent);
                }
                for (string? ancestor = parent; ancestor != null; ancestor = Path.GetDirectoryName(ancestor))
                    folders.Add(ancestor);
                continue;
            }

            if (missingParents?[i] is not (null or 0))
                throw new IOException("A new library target already exists.");
            writer.Write(true);
            Record(full, directory: false);
            writer.Write(File.GetCreationTimeUtc(full).Ticks);
            writer.Write(OperatingSystem.IsWindows() ? 0 : (int)File.GetUnixFileMode(full));
            AddParents(Path.GetDirectoryName(full)!);
        }
        foreach (var path in directories ?? [])
            AddParents(profile.Resolve(path));
        writer.Write(folders.Count);
        foreach (var folder in folders.Order(StringComparer.Ordinal))
        {
            writer.Write(profile.Relative(folder));
            Record(folder, directory: true);
            if (bindBirth)
            {
                var (birth, nanos) = FileAccessPolicy.DirectoryBirth(folder);
                writer.Write(birth);
                writer.Write(nanos);
            }
        }
        if (offline) writer.Write("profile-not-created");
        writer.Flush();
        var digest = Convert.ToHexStringLower(SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))));
        if (offline && reviewed != null && digest != reviewed)
            throw new IOException("The original library location changed.");
        return digest;

        void AddParents(string path)
        {
            while (folders.Add(path) && path != profile.Root)
                path = Path.GetDirectoryName(path) ?? throw new InvalidDataException("Invalid library root.");
        }

        void Record(string path, bool directory)
        {
            var stamp = FileAccessPolicy.Stamp(path, directory);
            writer.Write(stamp.Device);
            writer.Write(stamp.Number);
            writer.Write(stamp.Modified);
            writer.Write(stamp.Nanos);
        }
    }

    internal static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }
}

internal sealed partial class FileAccessPolicy
{
    // A just-deleted empty folder can be recreated with its old inode. Birth time adds
    // another stable check. Never fall back to ctime or mtime when a sibling is created.
    internal static (long Birth, uint Nanos) DirectoryBirth(string path)
    {
        if (!OperatingSystem.IsLinux()) return (Directory.GetCreationTimeUtc(path).Ticks, 0);
        const int AtCurrentDirectory = -100, NoFollow = 0x100;
        const uint BirthTime = 0x800;
        if (LinuxStatX(AtCurrentDirectory, path, NoFollow, BirthTime, out var info) != 0)
            throw new IOException("Cannot verify a library folder.");
        return (info.Mask & BirthTime) == 0 ? default : (info.Birth, info.BirthNanos);
    }
}
