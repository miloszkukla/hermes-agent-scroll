using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hermes.Context;

namespace Hermes.Tools;

internal sealed record CuratorPackage(string Digest, string Manifest);

public sealed partial class SkillBundleCatalog
{
    internal (string[] Members, string Revision) CuratorBundles(string[] secrets)
    {
        var scan = Scan(secrets);
        if (scan.Issues.Count != 0 || scan.Blocked.Count != 0 || scan.Count != scan.Entries.Count)
            throw new InvalidDataException("A bundle was skipped.");
        var entries = scan.Entries.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => e.Value).ToArray();
        return (entries.SelectMany(e => e.Info.Skills).Select(s => s.Split('/')[^1]).ToArray(),
            SkillCurator.Digest(entries.Select(e => new { e.Source.Identity, e.Source.Digest })));
    }
}

public sealed partial class SkillCatalog
{
    internal static string CuratorName(string name) => ValidateName(name);
    internal static FileAccessPolicy CuratorBuiltIns => Package;

    // Archive and restore use the same package policy as a reviewed skill proposal. Rebase
    // onto the real name in memory so frontmatter validation also works from the archive ID.
    internal CuratorPackage CuratorManifest(string root, string name, string? category, string[] secrets,
        SkillCurator.Budget budget, CancellationToken token)
    {
        var (paths, folders) = ArchiveEntries(root, token);
        var plan = new LibraryPlan("skills", name, category, "archive", []);
        var files = new List<LibraryFile>();
        var rows = new List<string>();
        var listing = new StringBuilder();
        var original = SkillFolder(plan);
        int remaining = ProposalByteLimit;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stamp = FileAccessPolicy.Stamp(_profile.Resolve(root), directory: true);
        foreach (var path in folders.Prepend(root).Order(StringComparer.Ordinal).Concat(paths))
        {
            token.ThrowIfCancellationRequested();
            budget.Entry();
            bool directory = path == root || folders.Contains(path);
            string relative = path == root ? "." : path[(root.Length + 1)..];
            if (!seen.Add(relative.Normalize()) || relative.Length > 512 || SecretRedactor.Redact(relative, secrets) != relative)
                throw new InvalidDataException();
            string full = _profile.Resolve(path);
            var identity = FileAccessPolicy.Stamp(full, directory);
            if (identity.Device != stamp.Device) throw new InvalidDataException();
            var mode = OperatingSystem.IsWindows() ? 0 : (int)File.GetUnixFileMode(full);
            if (directory)
            {
                var (birth, nanos) = FileAccessPolicy.DirectoryBirth(full);
                rows.Add(SkillCurator.Digest(new { relative, identity, birth, nanos, mode }));
                listing.Append(relative).Append("/\n");
                continue;
            }

            var bytes = ReadProposalFile(path, Math.Min(MaxFileBytes, remaining)) ?? throw new InvalidDataException();
            budget.Bytes(bytes.Length);
            remaining -= bytes.Length;
            string text = FileAccessPolicy.Decode(bytes);
            if (SecretRedactor.Redact(text, secrets) != text || FileAccessPolicy.Stamp(_profile.Resolve(path)) != identity)
                throw new InvalidDataException();
            files.Add(new(original + "/" + relative, bytes, null));
            string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            rows.Add(SkillCurator.Digest(new { relative, identity, mode, birthTime = File.GetCreationTimeUtc(full).Ticks, hash }));
            listing.Append(relative).Append("   ").Append(bytes.Length).Append(" bytes   ").Append(hash).Append('\n');
        }
        string digest = SkillCurator.Digest(rows);
        ValidatePlan(plan with { Files = files.ToArray(), Identity = digest });
        var after = ArchiveEntries(root, token);
        if (listing.Length > 48_000 || stamp != FileAccessPolicy.Stamp(_profile.Resolve(root), directory: true) ||
            !paths.SequenceEqual(after.Files) || !folders.Order().SequenceEqual(after.Folders.Order())) throw new IOException();
        return new(digest, listing.ToString());
    }
}

public sealed partial class SkillCurator
{
    internal sealed class Budget
    {
        private int _entries = 8192;
        private int _bytes = 32 * 1024 * 1024;
        internal void Entry() { if (--_entries < 0) throw new InvalidDataException(); }
        internal void Bytes(int count) { if ((_bytes -= count) < 0) throw new InvalidDataException(); }
    }

    internal static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static string? Folder(FileAccessPolicy scope, string path)
    {
        string full = scope.Resolve(path);
        if (!LibraryIdentity.Exists(full)) return null;
        var stamp = FileAccessPolicy.Stamp(full, directory: true);
        var (birth, nanos) = FileAccessPolicy.DirectoryBirth(full);
        return Digest(new { full, stamp, birth, nanos });
    }

    private sealed record Guide(string Name, string? Category, string Identity);

    private static Dictionary<string, Guide> Guides(FileAccessPolicy scope, string root, bool packaged,
        string[] secrets, Budget budget, CancellationToken token)
    {
        var results = new Dictionary<string, Guide>(StringComparer.Ordinal);
        if (Folder(scope, root) == null)
        {
            if (packaged) throw new InvalidDataException();
            return results;
        }
        Visit(root, null);
        return results;

        void Visit(string directory, string? category)
        {
            string? before = Folder(scope, directory);
            if (before == null) throw new IOException();
            int count = 0;
            foreach (var child in Directory.EnumerateFileSystemEntries(scope.Resolve(directory)))
            {
                token.ThrowIfCancellationRequested();
                budget.Entry();
                if (++count > 1024) throw new InvalidDataException();
                string name = Path.GetFileName(child);
                if (!packaged && category == null && name == ".usage.json") continue;
                SkillCatalog.CuratorName(name);
                if (SecretRedactor.Redact(name, secrets) != name) throw new InvalidDataException();
                string folder = scope.Relative(child);
                string identity = Folder(scope, folder) ?? throw new IOException();
                string relative = folder + "/SKILL.md";
                if (!LibraryIdentity.Exists(scope.Resolve(relative)))
                {
                    if (category != null) throw new InvalidDataException();
                    Visit(folder, name);
                    continue;
                }
                // Packaged paths are always protected, including guides for another platform.
                // Only their names and presence matter. No packaged instructions are evaluated.
                string revision;
                if (packaged)
                    revision = Digest(new { folderId = identity, file = FileAccessPolicy.Stamp(scope.Resolve(relative)) });
                else
                {
                    var main = SkillBundleCatalog.ReadSource(scope, relative, 256 * 1024);
                    budget.Bytes(Encoding.UTF8.GetByteCount(main.Text));
                    SkillCatalog.ValidateSkill(main.Text, relative, category);
                    revision = Digest(new { folderId = identity, main.Identity, main.Digest });
                }
                if (results.Count >= 1024 || !results.TryAdd(name, new(name, category, revision)))
                    throw new InvalidDataException();
            }
            if (Folder(scope, directory) != before) throw new IOException();
        }
    }
}
