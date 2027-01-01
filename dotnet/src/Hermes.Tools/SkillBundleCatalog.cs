// Native adaptation of agent/skill_bundles.py at 3adeaf6889d7de273a430f43b72c1df0ed474d2e.
// Copyright (c) 2025 Nous Research. Distributed under the MIT license in LICENSE.
using System.Security.Cryptography;
using System.Text;
using Hermes.Context;
using YamlDotNet.Core;

namespace Hermes.Tools;

/// <summary>Local aliases for private skill activation. No environment directory override or plugin lookup.</summary>
public sealed partial class SkillBundleCatalog
{
    private const string Folder = "skill-bundles";
    internal const int MaxFiles = 256, MaxFileBytes = 32 * 1024;
    private const int MaxMembers = 16, MaxPrompt = 64_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly FileAccessPolicy _profile;
    private readonly Func<IEnumerable<string>>? _knownSecrets;
    private readonly HashSet<string> _reserved = new(StringComparer.Ordinal)
    {
        "help", "quit", "exit", "new", "clear", "reset", "stop", "resume", "model", "tools",
        "skills", "skill", "bundles", "bundle", "reload", "memory", "settings", "profile", "pause"
    };
    private readonly Lock _gate = new();
    private SkillBundleInfo[] _previous = [];
    private IReadOnlyList<string> _issues = [];

    internal string ProfileHome => _profile.Root;

    public SkillBundleCatalog(string profileHome, IEnumerable<string>? reservedCommands = null,
        Func<IEnumerable<string>>? knownSecrets = null)
    {
        _profile = new FileAccessPolicy(profileHome);
        _knownSecrets = knownSecrets;
        if (reservedCommands == null) return;
        foreach (var name in reservedCommands)
            _reserved.Add(Slug(name.Trim().TrimStart('/')));
    }

    public IReadOnlyList<string> Issues
    {
        get
        {
            var secrets = Secrets();
            lock (_gate)
                return _issues.Select(issue => HasSecret(issue, secrets) ? "A bundle file is unavailable." : issue).ToArray();
        }
    }

    public IReadOnlyList<SkillBundleInfo> List() => Array.AsReadOnly(Refresh().After);

    public SkillBundleInfo? Get(string name)
    {
        var slug = Lookup(name);
        return slug == null ? null : Refresh().After.FirstOrDefault(b => b.Slug == slug);
    }

    public SkillBundleInfo? ResolveCommand(string command) => ResolveCommand(command, out _);

    public SkillBundleInfo? ResolveCommand(string command, out bool ambiguous)
    {
        ambiguous = false;
        if (string.IsNullOrEmpty(command) || command.Length > 65) return null;
        string key = command.StartsWith('/') ? command[1..] : command;
        var slug = key.ToLowerInvariant().Replace('_', '-');
        if (slug.Length == 0 || slug != Slug(slug) || _reserved.Contains(slug)) return null;
        var refresh = Refresh();
        ambiguous = refresh.Scan?.Blocked.Contains(slug) ?? true;
        return refresh.After.FirstOrDefault(b => b.Slug == slug);
    }

    public SkillBundleReload Reload()
    {
        var (before, after, _) = Refresh();
        var was = before.Select(b => b.Slug).ToHashSet(StringComparer.Ordinal);
        var now = after.Select(b => b.Slug).ToHashSet(StringComparer.Ordinal);
        return new(after.Where(b => !was.Contains(b.Slug)).ToArray(), before.Where(b => !now.Contains(b.Slug)).ToArray(),
            after.Where(b => was.Contains(b.Slug)).Select(b => b.Slug).ToArray(), after.Length);
    }

    // Always read current bytes. A same-size edit with preserved timestamps must invalidate the review.
    private (SkillBundleInfo[] Before, SkillBundleInfo[] After, Snapshot? Scan) Refresh()
    {
        // The host may also hold a settings lock while rechecking an approved turn.
        // Never call a host delegate under the catalog lock.
        var secrets = Secrets();
        lock (_gate)
        {
            var before = _previous.Where(b => !HasSecret(
                string.Join('\n', b.Name, b.Slug, b.Description, b.Instruction, b.FileName, string.Join('\n', b.Skills)), secrets)).ToArray();
            try
            {
                var scan = Scan(secrets);
                _previous = scan.Entries.Values.Select(e => e.Info).OrderBy(b => b.Slug, StringComparer.Ordinal).ToArray();
                _issues = scan.Issues.AsReadOnly();
                return (before, _previous, scan);
            }
            catch (Exception ex) when (FileError(ex))
            {
                _previous = [];
                _issues = ["Cannot safely inspect the profile bundle folder. Check access, links and file limits."];
            }
            return (before, _previous, null);
        }
    }

    private sealed class Snapshot
    {
        public readonly Dictionary<string, BundleDefinition> Entries = new(StringComparer.Ordinal);
        public readonly HashSet<string> Blocked = new(StringComparer.Ordinal);
        public readonly List<string> Issues = [];
        public int Count;
    }

    private Snapshot Scan(string[] secrets)
    {
        var result = new Snapshot();
        FileAccessPolicy.RejectLinkedAncestors(_profile.Root);
        string root = _profile.Resolve(Folder);
        if (!LibraryIdentity.Exists(root)) return result;
        var folder = FileAccessPolicy.Stamp(root, directory: true);
        var files = Directory.EnumerateFileSystemEntries(root).Take(1025).ToArray();
        if (files.Length > 1024) throw new InvalidDataException("Too many entries in the bundle folder.");
        foreach (var path in files.Order(StringComparer.Ordinal))
        {
            string file = Path.GetFileName(path);
            if (Path.GetExtension(file).ToLowerInvariant() is not (".yaml" or ".yml")) continue;
            if (++result.Count > MaxFiles) throw new InvalidDataException("Too many skill bundle definitions.");
            string label = "A bundle file";
            try
            {
                ValidateFileName(file, secrets);
                label = file;
                var source = ReadSource(_profile, Folder + "/" + file, MaxFileBytes);
                var info = Parse(file, source.Text, secrets);
                if (_reserved.Contains(info.Slug))
                {
                    result.Issues.Add($"{label} conflicts with a built-in command.");
                    continue;
                }
                if (result.Blocked.Contains(info.Slug) || !result.Entries.TryAdd(info.Slug, new(info, source)))
                {
                    result.Entries.Remove(info.Slug);
                    if (result.Blocked.Add(info.Slug))
                        result.Issues.Add($"Multiple definitions use /{info.Slug}. Rename a bundle to resolve the conflict.");
                }
            }
            catch (Exception ex) when (FileError(ex) || ex is YamlException)
            {
                result.Issues.Add($"{label} was skipped. Check YAML, file limits, credentials and links.");
            }
        }
        if (FileAccessPolicy.Stamp(_profile.Resolve(Folder), directory: true) != folder) throw Changed();
        return result;
    }

    internal static bool ValidFileName(string fileName)
    {
        try { ValidateFileName(fileName, []); return true; }
        catch (ArgumentException) { return false; }
    }

    private static void ValidateFileName(string file, string[] secrets)
    {
        if (string.IsNullOrEmpty(file) || file.Length > 180 || file.StartsWith('.') ||
            file.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
            Path.GetExtension(file).ToLowerInvariant() is not (".yaml" or ".yml") ||
            FileAccessPolicy.IsRestricted(file) || !SafeText(file, secrets)) throw InvalidDefinition();
        string device = file.Split('.')[0].TrimEnd().ToLowerInvariant();
        if (device is "con" or "prn" or "aux" or "nul" ||
            device.Length == 4 && device[..3] is "com" or "lpt" && "0123456789¹²³".Contains(device[3]))
            throw InvalidDefinition();
    }

    internal SkillBundleInfo ValidateFile(string fileName, byte[] bytes)
    {
        try
        {
            var secrets = Secrets();
            ValidateFileName(fileName, secrets);
            if (bytes.Length > MaxFileBytes) throw InvalidDefinition();
            var info = Parse(fileName, Decode(bytes), secrets);
            if (_reserved.Contains(info.Slug)) throw InvalidDefinition();
            return info;
        }
        catch (Exception ex) when (FileError(ex) || ex is YamlException)
        {
            throw new InvalidDataException("A bundle is unsafe, malformed or conflicts with a built-in command.");
        }
    }

    private static string Decode(ReadOnlySpan<byte> content) =>
        Utf8.GetString(content.StartsWith(Encoding.UTF8.Preamble) ? content[Encoding.UTF8.Preamble.Length..] : content);

    internal static BundleSource ReadSource(FileAccessPolicy scope, string relative, int maxBytes)
    {
        string id = LibraryIdentity.Capture(scope, [relative]);
        string full = scope.Resolve(relative);
        var stamp = FileAccessPolicy.Stamp(full);
        using var pin = FileAccessPolicy.PinGitPointer(full, stamp);
        var bytes = FileAccessPolicy.ReadPinned(full, pin, stamp, maxBytes);
        if (LibraryIdentity.Capture(scope, [relative]) != id) throw Changed();
        return new(id, Convert.ToHexStringLower(SHA256.HashData(bytes)), Decode(bytes));
    }

    private string? Lookup(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128) return null;
        if (name.StartsWith('/')) name = name[1..];
        if (name.Any(c => c is '/' or '\\' || FileAccessPolicy.UnsafeControl(c))) return null;
        var slug = Slug(name);
        return slug.Length is 0 or > 64 || _reserved.Contains(slug) ? null : slug;
    }

    private static string Slug(string name)
    {
        var result = new StringBuilder();
        bool hyphen = false;
        foreach (var rune in name.EnumerateRunes())
        {
            if (rune.Value is ' ' or '-' or '_') hyphen = result.Length > 0;
            else if (Rune.IsLetterOrDigit(rune))
            {
                if (hyphen) result.Append('-');
                result.Append(Rune.ToLowerInvariant(rune));
                hyphen = false;
            }
        }
        return result.ToString();
    }

    private string[] Secrets()
    {
        try { return _knownSecrets?.Invoke().ToArray() ?? []; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidOperationException("The profile credential check is unavailable.");
        }
    }

    private static bool HasSecret(string text, string[] secrets) => SecretRedactor.Redact(text, secrets) != text;

    private static bool FileError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException;

    private static IOException Changed() =>
        new("The bundle or one of its skills changed or is unavailable. Review it again.");
}
