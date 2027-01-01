using System.Text;
using Hermes.Application;
using Hermes.Tools;

namespace Hermes.Backup;

// Keep a callback to the active catalog, never a copy of the window's credentials.
internal sealed class LiveBundleGuard
{
    private readonly FileAccessPolicy.FileStamp _identity;
    private readonly (long, uint) _birth;
    internal SkillBundleCatalog Catalog { get; }

    internal LiveBundleGuard(Profile profile, SkillBundleCatalog catalog)
    {
        if (profile.Home != catalog.ProfileHome)
            throw new ArgumentException("Choose the skill bundle catalog for this profile.", nameof(catalog));
        FileAccessPolicy.RejectLinkedAncestors(profile.Home);
        _identity = FileAccessPolicy.Stamp(profile.Home, directory: true);
        _birth = FileAccessPolicy.DirectoryBirth(profile.Home);
        Catalog = catalog;
    }

    internal void Check(FileAccessPolicy source)
    {
        if (source.Root != Catalog.ProfileHome || FileAccessPolicy.Stamp(source.Root, directory: true) != _identity ||
            FileAccessPolicy.DirectoryBirth(source.Root) != _birth)
            throw new InvalidOperationException("The selected profile changed. Preview the backup again.");
    }
}

public static partial class ProfileBackup
{
    private const string BundleFolder = "skill-bundles", BundlePrefix = BundleFolder + "/";

    private static bool IsBundle(string path) => path.StartsWith(BundlePrefix, StringComparison.Ordinal) &&
        SkillBundleCatalog.ValidFileName(path[BundlePrefix.Length..]) &&
        Encoding.UTF8.GetByteCount(path.AsSpan(BundlePrefix.Length)) <= 255;

    private static void RegisterBundle(HashSet<string> files, string path)
    {
        // A ZIP exported on Linux must also have one distinct name per file on
        // a case-insensitive or Unicode-normalizing destination.
        if (files.Count >= SkillBundleCatalog.MaxFiles || !files.Add(path.Normalize()))
            throw new InvalidDataException("Too many skill bundles or conflicting bundle filenames.");
    }

    private static string[] SaveBundles(FileAccessPolicy source, FileAccessPolicy target, Preferences settings,
        LiveBundleGuard? live, CancellationToken token)
    {
        string directory = source.Resolve(BundleFolder);
        if (!LibraryIdentity.Exists(directory)) return [];
        var folder = FileAccessPolicy.Stamp(directory, directory: true);
        using var pin = FileAccessPolicy.HoldPlanFolder(directory, folder);
        string[] paths = Paths();
        if (paths.Length == 0) return [];

        var catalog = AgentHost.CreatePortableBundleCatalog(source.Root, settings);
        var slugs = new HashSet<string>(StringComparer.Ordinal);
        var stamps = new Dictionary<string, FileAccessPolicy.FileStamp>(StringComparer.Ordinal);
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            string full = source.Resolve(path);
            var stamp = FileAccessPolicy.Stamp(full);
            using var file = FileAccessPolicy.PinGitPointer(full, stamp);
            byte[] bytes = FileAccessPolicy.ReadPinned(full, file, stamp, SkillBundleCatalog.MaxFileBytes);
            var definition = catalog.ValidateFile(path[BundlePrefix.Length..], bytes);
            live?.Catalog.ValidateFile(definition.FileName, bytes);
            if (!slugs.Add(definition.Slug))
                throw new InvalidDataException("Multiple skill bundles use the same command. Resolve the conflict before retrying.");
            stamps.Add(path, stamp);
            target.WriteAtomic(path, bytes, replace: false);
        }

        // Recheck the catalog as a set. Discovery normally skips invalid definitions,
        // but a portable archive must account for every selected YAML file.
        if (!paths.SequenceEqual(Paths()) || stamps.Any(pair => FileAccessPolicy.Stamp(source.Resolve(pair.Key)) != pair.Value))
            throw new IOException("The skill bundle catalog changed. Preview the operation again.");
        return paths;

        string[] Paths()
        {
            FileAccessPolicy.CheckPlanHandle(pin, folder, directory: true);
            if (FileAccessPolicy.Stamp(source.Resolve(BundleFolder), directory: true) != folder)
                throw new IOException("The skill bundle folder changed. Preview the operation again.");
            var entries = Directory.EnumerateFileSystemEntries(directory).Take(1025).ToArray();
            if (entries.Length > 1024) throw new InvalidDataException("Too many entries in the skill bundle folder.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var selected = new List<string>();
            foreach (string entry in entries.Order(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (Path.GetExtension(entry).ToLowerInvariant() is not (".yaml" or ".yml")) continue;
                string path = BundlePrefix + Path.GetFileName(entry);
                if (!IsBundle(path)) throw new InvalidDataException("A skill bundle filename is unsafe or not portable.");
                RegisterBundle(names, path);
                selected.Add(path);
            }
            return selected.ToArray();
        }
    }
}
