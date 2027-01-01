using System.Security.Cryptography;
using System.Text.Json;
using Hermes.Application;
using Hermes.Tools;

namespace Hermes.Backup;

/// <summary>A preview exposes metadata only. Its source and content fingerprints are fixed at inspection time.</summary>
public sealed class BackupPreview
{
    internal BackupPreview(string archivePath, string sourceProfile, BackupContents contents, string fingerprint,
        Profile? source = null, string? root = null, string? destination = null, IReadOnlyList<SavedInput>? pending = null,
        LiveBundleGuard? live = null)
    {
        ArchivePath = archivePath;
        SourceProfile = sourceProfile;
        Source = source;
        Pending = pending;
        Live = live;
        Root = root;
        DestinationProfile = destination;
        DestinationHome = root == null ? null : Path.Combine(root, "profiles", destination!);
        Fingerprint = fingerprint;
        Files = Array.AsReadOnly(contents.Members.Select(entry => entry.Path).ToArray());
        TotalBytes = contents.Members.Sum(entry => entry.Length);
        Sessions = contents.Sessions;
        Projects = contents.Projects;
        QueuedInputs = contents.QueuedInputs;
        LocalAttachments = contents.LocalAttachments;
        Tasks = contents.Tasks;
        Routines = contents.Routines;
        Skills = contents.Skills;
        Bundles = contents.Bundles;
        Warnings = contents.Warnings.AsReadOnly();
    }

    internal string Fingerprint { get; }
    internal string? Root { get; }
    internal Profile? Source { get; }
    internal IReadOnlyList<SavedInput>? Pending { get; }
    internal LiveBundleGuard? Live { get; }
    public bool IsRestore => DestinationProfile != null;
    public string ArchivePath { get; }
    public string SourceProfile { get; }
    public string? DestinationHome { get; }
    public string? DestinationProfile { get; }
    public int FileCount => Files.Count;
    public long TotalBytes { get; }
    public int Sessions { get; }
    public int Projects { get; }
    public int QueuedInputs { get; }
    public int LocalAttachments { get; }
    public int Tasks { get; }
    public int Routines { get; }
    public int Skills { get; }
    public int Bundles { get; }
    public IReadOnlyList<string> Files { get; }
    public IReadOnlyList<string> Warnings { get; }
}

internal sealed record Member(string Path, long Length, string Sha256);

internal sealed class BackupContents
{
    internal List<Member> Members { get; } = [];
    internal int Sessions, Projects, QueuedInputs, LocalAttachments, Tasks, Routines, Skills, Bundles;
    internal List<string> Warnings { get; } =
    [
        "This ZIP is unencrypted. Chats, attachments, drafts, held queues, local paths and notes can contain private information.",
        "Credential files, environment values, custom provider endpoints, gateway, SSH, Docker, MCP, media and code integrations are excluded.",
        "Messaging profiles, delivery receipts, workspace files, skill resources, logs, caches and runtime locks are excluded.",
        "Gateway drafts and draft workspace permissions are excluded. Unsent attachments in other open windows are unavailable.",
        "Standing goals and recurring chat loops stay local. Previously sent prompts and replies remain in chat history.",
        "The memory and skill write inbox, its review settings and publication records stay local.",
        "Session retention settings and deletion approvals stay local. Restored chats are protected from automatic deletion.",
        "Retained file versions, their identifiers and their private file contents stay out of portable backups.",
        "Telegram destinations, pending continuation notes and messaging acceptance receipts stay on this machine.",
        "Curator pins, archives and receipts stay local. Restored agent-created guides are marked as imports and protected from archival.",
        "Restore starts in chat-only mode. Review history, identity, memory and skill instructions before use. Queued inputs stay held.",
        "Routines are paused, with workspace and delivery removed. Catch-up and automatic learning are disabled."
    ];

    internal string Fingerprint => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Members)));
}

/// <summary>Portable backups for one native profile. A restore never merges with an existing profile.</summary>
public static partial class ProfileBackup
{
    public static BackupPreview Preview(Profile profile, string archivePath, CancellationToken cancellationToken = default,
        IReadOnlyList<SavedInput>? pending = null, SkillBundleCatalog? liveBundles = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();
        string archive = CheckOutput(profile, archivePath);
        var snapshot = SnapshotPending(pending, cancellationToken);
        var live = liveBundles == null ? null : new LiveBundleGuard(profile, liveBundles);
        using var scratch = new Scratch();
        var data = Capture(profile.Home, profile.Name, scratch.Home, profile.Name, cancellationToken, snapshot, live: live);
        return new(archive, profile.Name, data, data.Fingerprint, source: profile, pending: snapshot, live: live);
    }

    public static string Create(BackupPreview preview, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (preview.Source is not { } source)
            throw new ArgumentException("Preview a backup before creating it.", nameof(preview));
        cancellationToken.ThrowIfCancellationRequested();
        string archive = CheckOutput(source, preview.ArchivePath);
        using var scratch = new Scratch();
        var data = Capture(source.Home, source.Name, scratch.Home, source.Name, cancellationToken, preview.Pending, live: preview.Live);
        if (data.Fingerprint != preview.Fingerprint)
            throw new InvalidOperationException("The selected profile data changed. Preview the backup again.");

        string temporary = Path.Combine(Path.GetDirectoryName(archive)!, ".hermes-backup-" + Guid.NewGuid().ToString("N"));
        bool created = false;
        try
        {
            using (var file = PrivateFile(temporary))
            {
                created = true;
                WriteArchive(file, scratch.Home, source.Name, data, cancellationToken);
                file.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            CheckOutput(source, archive);
            File.Move(temporary, archive, overwrite: false);
            created = false;
            return archive;
        }
        finally
        {
            if (created) File.Delete(temporary);
        }
    }

    public static BackupPreview PreviewRestore(string archivePath, string root, string profileName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string archive = ArchivePath(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        CheckDestination(root, profileName);
        using var extracted = new Scratch();
        using var staged = new Scratch();
        var manifest = ReadArchive(archive, extracted.Home, null, cancellationToken, out string fingerprint);
        var data = Stage(manifest, extracted.Home, staged.Home, profileName, cancellationToken);
        return new(archive, manifest.SourceProfile, data, fingerprint, root: root, destination: profileName);
    }

    public static Profile Restore(BackupPreview preview, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (preview.Root is not { } root || preview.DestinationProfile is not { } name)
            throw new ArgumentException("Preview a restore before applying it.", nameof(preview));
        cancellationToken.ThrowIfCancellationRequested();
        CheckDestination(root, name);
        using var extracted = new Scratch();
        var manifest = ReadArchive(preview.ArchivePath, extracted.Home, preview.Fingerprint, cancellationToken, out _);
        string profiles = Path.Combine(root, "profiles");
        CheckDestination(root, name);
        using var staged = new Scratch(profiles);
        Stage(manifest, extracted.Home, staged.Home, name, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        CheckDestination(root, name);
        Directory.Move(staged.Home, preview.DestinationHome!);
        return new Profile(root, name);
    }

    private static BackupContents Stage(Manifest manifest, string source, string destination, string name, CancellationToken token)
    {
        var data = Capture(source, manifest.SourceProfile, destination, name, token, restoring: true);
        var expected = manifest.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        if (!expected.SetEquals(data.Members.Select(member => member.Path)))
            throw new InvalidDataException("A backup entry cannot be restored into this profile layout.");
        return data;
    }

    private static void CheckDestination(string root, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !Profile.ValidName(name))
            throw new ArgumentException("Choose a valid new native profile name.", nameof(name));
        string destination = Path.Combine(root, "profiles", name);
        FileAccessPolicy.RejectLinkedAncestors(destination);
        for (var entry = Directory.GetParent(destination); entry != null; entry = entry.Parent)
            if (File.Exists(entry.FullName))
                throw new IOException("Choose a profile root that can contain a profiles directory.");
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new InvalidOperationException("That profile already exists. Choose a new profile name.");
    }

    private static string ArchivePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string archive = Path.GetFullPath(path);
        if (!Path.GetExtension(archive).Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
            FileAccessPolicy.IsRestricted(Path.GetFileName(archive)))
            throw new ArgumentException("Select a regular .zip archive.", nameof(path));
        FileAccessPolicy.RejectLinkedAncestors(archive);
        return archive;
    }

    private static string CheckOutput(Profile profile, string path)
    {
        string archive = ArchivePath(path);
        if (new FileAccessPolicy(Path.Combine(profile.Root, "profiles")).Includes(archive))
            throw new InvalidOperationException("Choose a backup file outside the profiles directory.");
        if (!Directory.Exists(Path.GetDirectoryName(archive)))
            throw new DirectoryNotFoundException("Choose an existing folder for the backup.");
        if (File.Exists(archive) || Directory.Exists(archive))
            throw new IOException("The backup path is already in use. Choose a new filename.");
        return archive;
    }

    private static FileStream PrivateFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    private sealed class Scratch : IDisposable
    {
        internal string Home { get; }

        internal Scratch(string? parent = null)
        {
            if (parent == null)
                Home = Directory.CreateTempSubdirectory("hermes-backup-").FullName;
            else
            {
                Home = Path.Combine(parent, ".restore-" + Guid.NewGuid().ToString("N"));
                if (OperatingSystem.IsWindows())
                    Directory.CreateDirectory(Home);
                else
                    Directory.CreateDirectory(Home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            FileAccessPolicy.RejectLinkedAncestors(Home);
        }

        public void Dispose()
        {
            if (Directory.Exists(Home)) Directory.Delete(Home, recursive: true);
        }
    }
}
