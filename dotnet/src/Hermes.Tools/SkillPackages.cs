using System.IO.Compression;

namespace Hermes.Tools;

public sealed partial class SkillCatalog
{
    /// <summary>Inspect a local skill folder, SKILL.md or ZIP archive without writing to the profile.</summary>
    public SkillPackagePreview PreviewImport(string sourcePath, string? category = null, CancellationToken cancellationToken = default) =>
        PreviewImportCore(sourcePath, category, null, cancellationToken);

    internal SkillPackagePreview PreviewOfficialImport(string sourcePath, string category,
        Func<string, SkillPackageFile, bool> reviewedExample, CancellationToken cancellationToken) =>
        PreviewImportCore(sourcePath, category, reviewedExample, cancellationToken);

    private SkillPackagePreview PreviewImportCore(string sourcePath, string? category,
        Func<string, SkillPackageFile, bool>? reviewedExample, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = FileAccessPolicy.LocalPackagePath(sourcePath);
        if (reviewedExample != null && (!IsArchive(source) || Directory.Exists(source)))
            throw new InvalidDataException("Official imports require a verified package archive.");
        var (info, files) = ReadPackage(source, category, cancellationToken, reviewedExample);
        var target = Path.GetDirectoryName(LocalPath(info.Name, info.Category))!;
        FileAccessPolicy.LocalPackagePath(target);
        var existing = List().FirstOrDefault(skill => skill.Name == info.Name);
        if (existing is { IsBundled: false } || Directory.Exists(target) || File.Exists(target))
            throw new IOException("A local skill or folder already exists. Archive it or choose a different name.");
        if (info.Category != null && File.Exists(_profile.Resolve(Path.Join("skills", info.Category, MainFile))))
            throw new IOException("The selected category is already a skill.");
        return new SkillPackagePreview(_profile.Root, info, source, target, false, existing?.IsBundled == true, files, reviewedExample);
    }

    /// <summary>Inspect all files that would be written to a new local .zip or .skill archive.</summary>
    public SkillPackagePreview PreviewExport(string name, string destinationPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var destination = FileAccessPolicy.LocalPackagePath(destinationPath);
        var parent = Path.GetDirectoryName(destination);
        if (!IsArchive(destination) || parent == null || !Directory.Exists(parent))
            throw new ArgumentException("Choose a new .zip or .skill file in an existing local directory.");
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("The export destination already exists. Choose a new file.");
        if (_profile.Includes(destination) || Package.Includes(destination))
            throw new UnauthorizedAccessException("Save the archive outside the profile and bundled skill directories.");
        FileAccessPolicy.CheckPackageSegment(Path.GetFileName(destination));
        var selected = Find(name);
        var source = FileAccessPolicy.LocalPackagePath(Path.GetDirectoryName(selected.Path)!);
        var (info, files) = ReadPackage(source, selected.Category, cancellationToken);
        return new SkillPackagePreview(_profile.Root, info, source, destination, true, false, files);
    }

    /// <summary>Apply a reviewed plan only if its source files and destination still match the preview.</summary>
    public Task ApplyAsync(SkillPackagePreview preview, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (preview.ProfileRoot != _profile.Root)
            throw new InvalidOperationException("Preview this skill package in the active profile before continuing.");
        return Task.Run(async () =>
        {
            if (preview.IsExport)
            {
                VerifyPreview(preview, PreviewExport(preview.Name, preview.DestinationPath, cancellationToken));
                WriteArchive(preview, cancellationToken);
                return;
            }

            FileAccessPolicy.LocalPackagePath(_profile.Root);
            using var lease = await LibraryLease.AcquireAsync(_profile, cancellationToken).ConfigureAwait(false);
            VerifyPreview(preview, PreviewImportCore(preview.SourcePath, preview.Category, preview.ReviewedExample, cancellationToken));
            Install(preview, cancellationToken);
            SkillUsage.Saved(_profile, preview.Name, preview.ReviewedExample != null ? "hub" : "import");
        }, cancellationToken);
    }

    private static void VerifyPreview(SkillPackagePreview expected, SkillPackagePreview current)
    {
        if (expected.SourcePath != current.SourcePath || expected.DestinationPath != current.DestinationPath ||
            expected.ShadowsBundled != current.ShadowsBundled || !expected.Files.SequenceEqual(current.Files))
            throw new IOException("The skill package changed. Preview it again before continuing.");
    }

    private void Install(SkillPackagePreview preview, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var parent = _profile.Resolve(Path.GetDirectoryName(preview.DestinationPath)!);
        var stage = Path.Join(parent, ".hermes-tmp-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(stage);
        else
            Directory.CreateDirectory(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var staged = new FileAccessPolicy(stage);
        try
        {
            foreach (var file in preview.Files)
            {
                token.ThrowIfCancellationRequested();
                staged.WriteAtomic(file.RelativePath, file.Encode(), false);
            }
            token.ThrowIfCancellationRequested();
            Directory.Move(staged.Resolve("."), _profile.Resolve(preview.DestinationPath));
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    private static void WriteArchive(SkillPackagePreview preview, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var folder = preview.Category == null ? preview.Name : $"{preview.Category}/{preview.Name}";
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in preview.Files)
            {
                token.ThrowIfCancellationRequested();
                var entry = zip.CreateEntry($"{folder}/{file.RelativePath}", CompressionLevel.Fastest);
                entry.ExternalAttributes = unchecked((int)0x81800000); // Regular file, 0600
                using var output = entry.Open();
                output.Write(file.Encode());
            }
        }
        token.ThrowIfCancellationRequested();
        var destination = FileAccessPolicy.LocalPackagePath(preview.DestinationPath);
        var scope = new FileAccessPolicy(Path.GetDirectoryName(destination)!);
        scope.WriteAtomic(destination, buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)), false);
    }

    private static bool IsArchive(string path) =>
        path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".skill", StringComparison.OrdinalIgnoreCase);
}
