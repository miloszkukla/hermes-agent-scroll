// Read-only adaptation of hermes_cli/plugins_discovery.py and plugins_cmd.py at
// 3adeaf6889d7de273a430f43b72c1df0ed474d2e. Copyright (c) 2025 Nous Research, MIT license.
using Hermes.Context;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Application;

public sealed record PluginEntry(string Name, string? Version, string Status)
{
    public bool Compatible => false;
    public bool Active => false;
}

public sealed record PluginInventory(bool External, IReadOnlyList<PluginEntry> Plugins, IReadOnlyList<string> Warnings)
{
    public string RuntimeNotice => "Python plugin settings only. This .NET client cannot load or run these plugins.";
}

public sealed partial class AgentHost
{
    public PluginInventory InspectPlugins(string? sourceHome = null, CancellationToken token = default)
    {
        string[] secrets;
        lock (_settingsLock)
            secrets = KnownSecrets(_settings, _temporaryKey).Concat(KnownSecrets(_persisted, null)).Distinct().ToArray();
        return PluginReader.Read(sourceHome ?? Profile.Home, sourceHome != null, secrets, token);
    }
}

// Neither discovery nor status inspection imports plugin code. Only safe labels cross the API boundary.
internal sealed partial class PluginReader(FileAccessPolicy files, string[] secrets, CancellationToken token)
{
    private const int MaxEntries = 1024, MaxManifests = 128;
    private sealed class InventoryLimitException : Exception;
    private const string Skipped = "Some plugin entries were unsafe, unreadable or malformed and were skipped.";
    private static readonly string[] ManifestNames = ["plugin.yaml", "plugin.yml", "plugin.json"];
    private readonly HashSet<string> _warnings = [];
    private readonly List<(string Key, string Name, string? Version)> _items = [];
    private int _entries, _manifests;

    internal static PluginInventory Read(string home, bool external, string[] secrets, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (string.IsNullOrWhiteSpace(home) || home.StartsWith(@"\\", StringComparison.Ordinal) ||
                home.StartsWith("//", StringComparison.Ordinal) || home.Any(FileAccessPolicy.UnsafeControl))
                throw new InvalidDataException();
            var root = ProfileFileLock.PhysicalPath(Path.GetFullPath(home));
            if (Path.GetPathRoot(root) is not { } volume || root == volume || root.StartsWith(@"\\", StringComparison.Ordinal) ||
                OperatingSystem.IsWindows() && (root.AsSpan(volume.Length).Contains(':') ||
                    new DriveInfo(volume).DriveType == DriveType.Network))
                throw new InvalidDataException();

            // Check each component in order, before looking inside any child.
            string current = volume;
            foreach (string part in root[volume.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (!Present(current) && !external) return new(false, [], []);
                FileAccessPolicy.Stamp(current, directory: true);
            }
            return new PluginReader(new FileAccessPolicy(root), secrets, token).Inventory(external);
        }
        catch (InventoryLimitException)
        {
            throw new InvalidOperationException("Plugin inspection supports up to 1,024 directory entries and 128 manifests.");
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            throw new InvalidOperationException("Cannot safely inspect this Hermes home. Choose an existing local folder without links.");
        }
    }

    private static bool Present(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException();
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private PluginInventory Inventory(bool external)
    {
        var home = FileAccessPolicy.Stamp(files.Root, directory: true);
        string directory = files.Resolve("plugins");
        if (!Present(directory)) return new(external, [], []);
        Discover(directory, null);

        var enabled = new HashSet<string>(StringComparer.Ordinal);
        var disabled = new HashSet<string>(StringComparer.Ordinal);
        bool settings = true;
        try
        {
            string config = files.Resolve("config.yaml");
            if (Present(config)) ReadYaml(Contents(config, 1024 * 1024), enabled, disabled);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            settings = false;
            _warnings.Add("Python plugin settings were unsafe, unreadable or malformed. Status is unavailable.");
        }

        FileAccessPolicy.RejectLinkedAncestors(files.Root);
        if (FileAccessPolicy.Stamp(files.Root, directory: true) != home) throw new IOException();
        token.ThrowIfCancellationRequested();

        var counts = _items.CountBy(item => item.Key, StringComparer.Ordinal).ToDictionary();
        string Status(string key, string name)
        {
            if (!settings || counts[key] != 1) return "unavailable";
            bool Listed(HashSet<string> entries) => entries.Contains(key) || !counts.ContainsKey(name) && entries.Contains(name);
            return Listed(disabled) ? "disabled" : Listed(enabled) ? "enabled" : "not enabled";
        }
        var entries = _items.Select(item => new PluginEntry(item.Name, item.Version, Status(item.Key, item.Name)))
            .OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        return new(external, Array.AsReadOnly(entries), Array.AsReadOnly(_warnings.ToArray()));
    }

    private void Discover(string directory, string? category)
    {
        var folder = FileAccessPolicy.Stamp(files.Resolve(directory), directory: true);
        var children = Directory.EnumerateFileSystemEntries(directory).Take(MaxEntries - _entries + 1).ToArray();
        _entries += children.Length;
        if (_entries > MaxEntries) throw new InventoryLimitException();
        foreach (string path in children.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            string leaf = Path.GetFileName(path);
            if (leaf.StartsWith('.') || leaf.StartsWith("__", StringComparison.Ordinal)) continue;
            try
            {
                if (!File.GetAttributes(files.Resolve(path)).HasFlag(FileAttributes.Directory)) continue;
                var child = FileAccessPolicy.Stamp(path, directory: true);
                string? manifest = ManifestNames.Select(name => Path.Combine(path, name)).FirstOrDefault(Present);
                if (manifest == null)
                {
                    if (category == null) Discover(path, leaf);
                    continue;
                }
                if (++_manifests > MaxManifests) throw new InventoryLimitException();
                var bytes = Contents(manifest, 64 * 1024);
                var (name, version) = manifest.EndsWith(".json", StringComparison.Ordinal)
                    ? ReadJson(bytes) : ReadYaml(bytes);
                if (name is not { Length: > 0 and <= 64 } || !char.IsAsciiLetterOrDigit(name[0]) ||
                    !SafeLabel(name) || FileAccessPolicy.Stamp(files.Resolve(path), directory: true) != child)
                    throw new InvalidDataException();
                if (version != null && (version.Length is 0 or > 48 || !SafeLabel(version) ||
                    !char.IsAsciiDigit(version[0]) && !(version is ['v' or 'V', var next, ..] && char.IsAsciiDigit(next))))
                {
                    version = null;
                    _warnings.Add("Some version labels were withheld.");
                }
                _items.Add((category == null ? name : category + "/" + leaf, name, version));
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or InventoryLimitException))
            {
                _warnings.Add(Skipped);
            }
        }
        if (FileAccessPolicy.Stamp(files.Resolve(directory), directory: true) != folder) throw new IOException();
    }

    private bool SafeLabel(string value) =>
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') &&
        !value.Contains("..", StringComparison.Ordinal) && SecretRedactor.Redact(value, secrets) == value;

    private byte[] Contents(string path, int maxBytes)
    {
        var stamp = FileAccessPolicy.Stamp(files.Resolve(path));
        // On Unix, openat walks the entire path with O_NOFOLLOW. The shared
        // lock is nonblocking and opens only existing files for reading.
        using var pin = ProfileFileLock.Open(path, create: false, exclusive: false);
        files.Resolve(path);
        var bytes = FileAccessPolicy.ReadPinned(path, pin.Handle, stamp, maxBytes);
        files.Resolve(path);
        return bytes;
    }
}
