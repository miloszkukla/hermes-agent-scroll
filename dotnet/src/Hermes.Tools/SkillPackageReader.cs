using System.IO.Compression;
using System.Text;
using Hermes.Context;

namespace Hermes.Tools;

public sealed partial class SkillCatalog
{
    private static (SkillInfo Info, SkillPackageFile[] Files) ReadPackage(string source, string? category, CancellationToken token,
        Func<string, SkillPackageFile, bool>? reviewedExample = null)
    {
        var reader = new PackageReader(reviewedExample);
        string? folderName = null;
        if (Directory.Exists(source) || Path.GetFileName(source) == MainFile)
        {
            var folder = Directory.Exists(source) ? source : Path.GetDirectoryName(source)!;
            folderName = ValidateName(Path.GetFileName(folder));
            var parent = Directory.GetParent(folder);
            if (category == null && parent?.Parent?.Name is "skills" or "optional-skills" or "BundledSkills")
                category = parent.Name;
            reader.ReadFolder(folder, token);
        }
        else if (IsArchive(source))
            reader.ReadArchive(source, token);
        else
            throw new ArgumentException("Choose a local skill folder, SKILL.md, .zip or .skill file.");
        return reader.Manifest(folderName, category, token);
    }

    // Every input route is subject to the same per-file, total, depth and entry limits.
    // Nothing is extracted to disk until the entire package has passed review.
    private sealed class PackageReader(Func<string, SkillPackageFile, bool>? reviewedExample)
    {
        private const int MaxEntries = 512;
        private const int MaxBytes = 4 * 1024 * 1024;
        private const int MaxArchiveBytes = 5 * 1024 * 1024;
        private readonly Dictionary<string, (string Path, bool Directory)> _paths = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _entries = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<SkillPackageFile> _files = [];
        private int _total;

        private void Register(string path, bool directory)
        {
            if (path.Length is 0 or > 512 || _entries.Count >= MaxEntries)
                throw new InvalidDataException("A skill package can contain up to 512 entries with paths up to 512 characters.");
            if (!_entries.Add(path))
                throw new InvalidDataException("A skill package cannot contain duplicate paths.");
            var segments = path.Split('/');
            if (segments.Length > 13) throw new InvalidDataException("The skill folder structure is too deep.");
            var prefix = "";
            for (var index = 0; index < segments.Length; index++)
            {
                var segment = segments[index];
                FileAccessPolicy.CheckPackageSegment(segment);
                prefix = index == 0 ? segment : prefix + "/" + segment;
                var isDirectory = directory || index < segments.Length - 1;
                var key = prefix.Normalize(NormalizationForm.FormC);
                if (_paths.TryGetValue(key, out var previous) && previous != (prefix, isDirectory))
                    throw new InvalidDataException("The package contains conflicting file or directory names.");
                _paths[key] = (prefix, isDirectory);
            }
        }

        private void CountBytes(long length)
        {
            if (length is < 0 or > MaxFileBytes || _total + length > MaxBytes)
                throw new InvalidDataException("Use up to 256 KiB per skill file and 4 MiB in total.");
            _total += (int)length;
        }

        private void AddFile(string path, byte[] bytes)
        {
            var text = FileAccessPolicy.Decode(bytes);
            CheckText(text);
            _files.Add(new SkillPackageFile(path, bytes.Length, text) { HasBom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) });
        }

        private static void CheckText(string text)
        {
            if (text.Any(c => FileAccessPolicy.UnsafeControl(c) && c is not ('\t' or '\r' or '\n')))
                throw new InvalidDataException("Skill files must be UTF-8 text without hidden or directional control characters.");
        }

        internal void ReadFolder(string folder, CancellationToken token)
        {
            var scope = new FileAccessPolicy(folder);
            var pending = new Stack<string>();
            pending.Push(folder);
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            while (pending.TryPop(out var directory))
            {
                foreach (var item in new DirectoryInfo(scope.Resolve(directory)).EnumerateFileSystemInfos("*", options))
                {
                    token.ThrowIfCancellationRequested();
                    var relative = scope.Relative(item.FullName);
                    Register(relative, item is DirectoryInfo);
                    if (item.Attributes.HasFlag(FileAttributes.ReparsePoint) || item.LinkTarget != null)
                        throw new UnauthorizedAccessException("Links and reparse points cannot be included in a skill package.");
                    if (item is DirectoryInfo) pending.Push(item.FullName);
                    else
                    {
                        var bytes = scope.ReadBytes(item.FullName, MaxFileBytes);
                        CountBytes(bytes.Length);
                        AddFile(relative, bytes);
                    }
                }
            }
        }

        internal void ReadArchive(string source, CancellationToken token)
        {
            var scope = new FileAccessPolicy(Path.GetDirectoryName(source)!);
            using var buffer = new MemoryStream(scope.ReadBytes(source, MaxArchiveBytes), writable: false);
            using var archive = new ZipArchive(buffer, ZipArchiveMode.Read);
            if (archive.Entries.Count > MaxEntries)
                throw new InvalidDataException("A skill package can contain up to 512 entries.");
            foreach (var entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                var directory = entry.FullName.EndsWith('/');
                var path = directory ? entry.FullName[..^1] : entry.FullName;
                Register(path, directory);
                var mode = (entry.ExternalAttributes >> 16) & 0xF000;
                if (entry.IsEncrypted || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                    !directory && (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0 ||
                    mode != 0 && mode != (directory ? 0x4000 : 0x8000) ||
                    directory && entry.Length != 0)
                    throw new InvalidDataException("Only regular, unencrypted files and directories are supported.");
                if (directory) continue;
                CountBytes(entry.Length);
                var bytes = new byte[(int)entry.Length];
                using var input = entry.Open();
                input.ReadExactly(bytes);
                if (input.ReadByte() != -1)
                    throw new InvalidDataException("The ZIP entry exceeds its declared size.");
                AddFile(path, bytes);
            }
        }

        internal (SkillInfo, SkillPackageFile[]) Manifest(string? folderName, string? category, CancellationToken token)
        {
            var main = _files.Where(file => Path.GetFileName(file.RelativePath) == MainFile).ToArray();
            if (main.Length != 1)
                throw new InvalidDataException("A skill package must contain exactly one SKILL.md.");
            var header = main[0];
            var prefix = header.RelativePath[..^MainFile.Length];
            if (prefix.Length != 0)
            {
                if (folderName != null)
                    throw new InvalidDataException("Select the skill folder containing SKILL.md.");
                var parts = prefix[..^1].Split('/');
                if (parts.Length == 3 && parts[0] is "skills" or "optional-skills")
                    parts = parts[1..];
                if (parts.Length > 2)
                    throw new InvalidDataException("Use a single skill folder, optionally nested in its category.");
                folderName = ValidateName(parts[^1]);
                if (parts.Length == 2) category ??= ValidateName(parts[0]);
            }
            if (category != null) ValidateName(category);
            var skill = Metadata(header.Content, header.RelativePath, category, false, requireFolderName: false)
                ?? throw new ArgumentException("This skill does not support the current platform.");
            ValidateName(skill.Name);
            CheckText(skill.Description);
            if (folderName != null && skill.Name != folderName)
                throw new ArgumentException("The skill name in the header must match its folder name.");
            if (_paths.Values.Count(item => item.Path.StartsWith(prefix, StringComparison.Ordinal)) > MaxEntries)
                throw new InvalidDataException("The installed skill would exceed 512 files and folders.");
            foreach (var path in _paths.Values)
                if (!path.Path.StartsWith(prefix, StringComparison.Ordinal) &&
                    !(path.Directory && prefix.StartsWith(path.Path + "/", StringComparison.Ordinal)))
                    throw new InvalidDataException("All package entries must belong to the same skill folder.");

            var bundled = Bundled.Value.FirstOrDefault(item => item.Name == skill.Name);
            var result = new List<SkillPackageFile>();
            foreach (var file in _files.OrderBy(item => item.RelativePath, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                var relative = file.RelativePath[prefix.Length..];
                var archivePath = category == null ? $"{skill.Name}/{relative}" : $"{category}/{skill.Name}/{relative}";
                if (Encoding.UTF8.GetByteCount(archivePath) > 512)
                    throw new InvalidDataException("Keep the full skill archive path within 512 UTF-8 bytes.");
                if (relative is not (MainFile or "README.md" or "CHANGELOG.md" or "LICENSE" or "LICENSE.md" or "LICENSE.txt"))
                    Resource(relative);
                var entry = file with { RelativePath = relative };
                if (SecretRedactor.Redact(file.Content) != file.Content && !MatchesBundled(bundled, relative, file.Content))
                {
                    if (reviewedExample?.Invoke(skill.Name, entry) != true)
                        throw new InvalidDataException($"Remove possible credentials from {relative} before transferring the skill.");
                    entry = entry with { IsReviewedExample = true };
                }
                result.Add(entry);
            }
            return (skill, result.ToArray());
        }

        // Some trusted upstream guides show example environment variables and authorization headers.
        private static bool MatchesBundled(SkillInfo? skill, string relative, string content)
        {
            if (skill == null) return false;
            var path = Path.Join(Path.GetDirectoryName(skill.Path), relative);
            return File.Exists(path) && Package.ReadText(path, MaxFileBytes) == content;
        }
    }
}

internal sealed partial class FileAccessPolicy
{
    internal static string LocalPackagePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.Any(UnsafeControl))
            throw new ArgumentException("Choose an ordinary local path.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        for (var file = new DirectoryInfo(full); file != null; file = file.Parent)
            RejectLink(file.FullName);
        return full;
    }

    internal static void CheckPackageSegment(string segment)
    {
        if (segment.Length == 0 || Encoding.UTF8.GetByteCount(segment) > 255 ||
            segment.StartsWith('.') || segment.EndsWith('.') || segment.EndsWith(' ') ||
            segment.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
            segment.Any(UnsafeControl) ||
            DeviceName().IsMatch(segment) || IsRestricted(segment))
            throw new InvalidDataException("Use ordinary, portable skill paths without hidden files or protected locations.");
    }
}
