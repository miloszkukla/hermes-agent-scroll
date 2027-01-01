using System.Text;
using Hermes.Application;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Migration;

public sealed record MigrationOptions(
    bool Provider = true,
    bool Identity = true,
    bool Memory = true,
    bool Skills = true,
    bool Sessions = true);

/// <summary>Immutable preview. Contains counts and portable settings, never credential values or file contents.</summary>
public sealed class MigrationPreview
{
    internal MigrationPreview(MigrationSource source)
    {
        SourceHome = source.SourceHome;
        Root = source.Root;
        DestinationHome = source.DestinationHome;
        ProfileName = source.ProfileName;
        Options = source.Options;
        Kind = source.Kind;
        Provider = source.Provider;
        Model = source.Provider == null || source.Settings.Model.Length == 0 ? null : source.Settings.Model;
        Identity = source.Documents.ContainsKey("SOUL.md");
        Instructions = source.Instructions;
        MemoryFiles = source.Documents.Keys.Count(p => p.StartsWith("memories/", StringComparison.Ordinal));
        MemoryEntries = source.Documents.Where(item => item.Key.StartsWith("memories/", StringComparison.Ordinal))
            .Sum(item => item.Value.ReplaceLineEndings("\n").Split("\n§\n",
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length);
        Skills = source.Documents.Keys.Count(p => p.EndsWith("/SKILL.md", StringComparison.Ordinal));
        Sessions = source.Sessions;
        Warnings = source.Warnings.AsReadOnly();
        Fingerprint = source.Fingerprint;
    }

    internal string Root { get; }
    internal byte[] Fingerprint { get; }
    public string SourceHome { get; }
    public string DestinationHome { get; }
    public string ProfileName { get; }
    public MigrationOptions Options { get; }
    public MigrationKind Kind { get; }
    public bool IsOpenClaw => Kind == MigrationKind.OpenClaw;
    public string? Provider { get; }
    public string? Model { get; }
    public bool Identity { get; }
    public bool Instructions { get; }
    public int MemoryFiles { get; }
    public int MemoryEntries { get; }
    public int Skills { get; }
    public int Sessions { get; }
    public IReadOnlyList<string> Warnings { get; }
}

public static class HermesMigration
{
    /// <summary>Inspect one source home. No native profile is created until Import.</summary>
    public static MigrationPreview Preview(string sourceHome, string root, string profileName,
        MigrationOptions? options = null, CancellationToken cancellationToken = default)
    {
        return AgentMigration.Preview(MigrationKind.Hermes, sourceHome, root, profileName, options, cancellationToken);
    }

    /// <summary>Recheck the preview, stage the entire new profile privately, then publish by directory rename.</summary>
    public static Profile Import(MigrationPreview preview, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        using var source = MigrationSource.Capture(preview.SourceHome, preview.Root, preview.ProfileName,
            preview.Options, cancellationToken, preview.Kind);
        if (!source.Fingerprint.AsSpan().SequenceEqual(preview.Fingerprint))
            throw new InvalidOperationException("The selected source files have changed. Preview the migration again.");
        if (source.Documents.Count == 0 && source.Provider == null && source.Sessions == 0)
            throw new InvalidOperationException($"No selected data can be imported from this {source.SourceName} home.");

        cancellationToken.ThrowIfCancellationRequested();
        source.CheckDestination();
        string profiles = Path.Combine(source.Root, "profiles");
        string scratch = Path.Combine(profiles, ".import-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(scratch);
        else
            Directory.CreateDirectory(scratch, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var profile = new Profile(scratch, source.ProfileName);
            profile.Save(source.Settings);
            var files = new FileAccessPolicy(profile.Home);
            foreach (var (relative, text) in source.Documents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                files.WriteAtomic(relative, Encoding.UTF8.GetBytes(text), replace: false);
            }
            if (source.Sessions > 0)
            {
                using var store = new SessionStore(profile.SessionsPath, profile.Name);
                var imported = store.ImportForMigration(source.Database!, source.Redact, cancellationToken);
                if (imported.Count != preview.Sessions)
                    throw new InvalidDataException("The session count changed during migration. Preview again.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            source.CheckDestination();
            Directory.Move(profile.Home, source.DestinationHome);
            return new Profile(source.Root, source.ProfileName);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }
}
