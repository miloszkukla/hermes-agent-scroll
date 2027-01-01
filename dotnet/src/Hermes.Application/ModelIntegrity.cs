using Hermes.Context;
using Hermes.LocalModels;

namespace Hermes.Application;

public sealed record VerifiedStagedModel(StagedModel Copy, string Sha256)
{
    public override string ToString() => Copy.Model;
}

public sealed partial class AgentHost
{
    public async Task<VerifiedStagedModel> VerifyStagedModelAsync(string modelPath,
        IProgress<ModelStageProgress>? progress = null, CancellationToken token = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _localLifetime.Token);
        return await VerifyCopyAsync(Profile, modelPath, RedactCredentials, progress, lifetime.Token).ConfigureAwait(false);
    }

    // The standalone verifier has no need to open a host, conversation database or providers.
    internal static Task<VerifiedStagedModel> VerifyStagedModelAsync(Profile profile, string modelPath,
        IProgress<ModelStageProgress>? progress = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var secrets = KnownSecrets(profile.Load(), null);
        return VerifyCopyAsync(profile, modelPath, text => SecretRedactor.Redact(text, secrets), progress, token);
    }

    private static Task<VerifiedStagedModel> VerifyCopyAsync(Profile profile, string path, Func<string, string> redact,
        IProgress<ModelStageProgress>? progress, CancellationToken token) => Task.Run(() =>
    {
        using var held = ModelIntegrity.Open(profile, path, requireStaged: true, token);
        var file = held.File;
        if (redact(file.Path) != file.Path)
            throw new ArgumentException("Choose a model file and profile path that can be reviewed without redaction.");
        var info = LocalModelInspector.Inspect(file, null, null, LocalCapacity.Detect(), token);
        if (info.Header.Role != GgufRole.Model || redact(info.Model) != info.Model)
            throw new InvalidDataException("Choose a standalone text GGUF from this profile's model library.");
        held.VerifyContent(token, progress);
        return new VerifiedStagedModel(new(info.Model, file.Path, file.Length, file.LastWriteTimeUtc), held.Digest!);
    }, token);
}

/// <summary>Bind the profile directory, selected path and file through verification, approval and startup.</summary>
internal sealed class ModelIntegrity : IDisposable
{
    private readonly ModelFolder? _folder;
    internal LocalFile File { get; }
    internal string? Digest { get; }

    private ModelIntegrity(LocalFile file, ModelFolder? folder, string? digest) =>
        (File, _folder, Digest) = (file, folder, digest);

    internal static ModelIntegrity Open(Profile profile, string path, bool requireStaged, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var full = LocalFiles.ValidatePath(path, executable: false);
        var name = Path.GetFileName(full);
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        bool managed = full.StartsWith(Path.Join(profile.Home, "models") + Path.DirectorySeparatorChar, comparison);
        bool named = ModelFolder.TryManagedName(name, out var digest, out var size);
        if (!managed && (requireStaged || OtherLibrary(profile, full, comparison)))
            throw new ArgumentException("Choose a staged copy from the selected profile.");
        if (!named && (managed || name.Length > 70 && name.StartsWith("model-", StringComparison.OrdinalIgnoreCase) &&
            name[6..70].All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("The staged model filename is invalid. Stage the original GGUF again.");

        var folder = managed ? new ModelFolder(profile.Home) : null;
        LocalFile? file = null;
        try
        {
            if (folder != null && !folder.Candidates(token).Any(row => row.Path == full && row.Size == size))
                throw new InvalidDataException("Choose a direct, correctly named copy from this profile's model library.");
            file = LocalFiles.OpenModel(full, token);
            if (named && file.Length != size)
                throw new InvalidDataException("The model size does not match the staged filename. Check the original file.");
            var held = new ModelIntegrity(file, folder, named ? digest : null);
            held.Recheck(token);
            return held;
        }
        catch
        {
            file?.Dispose();
            folder?.Dispose();
            throw;
        }
    }

    private static bool OtherLibrary(Profile profile, string path, StringComparison comparison)
    {
        string profiles = Path.Join(profile.Root, "profiles") + Path.DirectorySeparatorChar;
        if (!path.StartsWith(profiles, comparison)) return false;
        int separator = path.IndexOf(Path.DirectorySeparatorChar, profiles.Length);
        return separator >= 0 && path.AsSpan(separator + 1).StartsWith("models" + Path.DirectorySeparatorChar, comparison);
    }

    internal void VerifyContent(CancellationToken token, IProgress<ModelStageProgress>? progress = null)
    {
        Recheck(token);
        if (Digest == null) return;
        long next = 0;
        var actual = File.ReadDigest(token, check: offset =>
        {
            if (progress == null || offset < next) return;
            next = offset + (16L << 20);
            progress.Report(new("Verifying", offset, File.Length));
            token.ThrowIfCancellationRequested();
        });
        if (actual != Digest)
            throw new InvalidDataException("The model SHA-256 does not match the staged filename. Check the original file.");
        progress?.Report(new("Verifying", File.Length, File.Length));
        Recheck(token);
    }

    internal void Recheck(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_folder != null)
        {
            _folder.Verify();
            File.RequireOwner();
            if (!ModelStore.Private(File.Identity))
                throw new UnauthorizedAccessException("Use an owner-only staged model with permission 0600.");
        }
        File.Recheck(token);
    }

    public void Dispose()
    {
        File.Dispose();
        _folder?.Dispose();
    }
}
