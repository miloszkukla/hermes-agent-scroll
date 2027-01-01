using Hermes.Core;
using Hermes.LocalModels;
using static Hermes.LocalModels.LocalModelInspector;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    private int _stagingModel;

    public async Task<IReadOnlyList<StagedModel>> ListStagedModelsAsync(CancellationToken token = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _localLifetime.Token);
        var ct = lifetime.Token;
        return await Task.Run(() => new ModelStore(Profile.Home, RedactCredentials, Pause.EnsureRunning).List(ct), ct)
            .ConfigureAwait(false);
    }

    public async Task<StagedModel?> StageModelAsync(string modelPath, ApprovalHandler approval, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(approval);
        token.ThrowIfCancellationRequested();
        Pause.EnsureRunning();
        if (Interlocked.CompareExchange(ref _stagingModel, 1, 0) != 0)
            throw new InvalidOperationException("Finish or cancel the current model import first.");
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _localLifetime.Token);
            var ct = lifetime.Token;
            var store = new ModelStore(Profile.Home, RedactCredentials, Pause.EnsureRunning);
            return await Task.Run(() => store.StageAsync(modelPath, approval, ct), ct).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref _stagingModel, 0); }
    }
}

internal sealed partial class ModelStore(string home, Func<string, string> redact, Action authorize, Func<string, long?>? free = null)
{
    internal const long ReserveBytes = 512L << 20;
    private const long CheckInterval = 16L << 20;

    internal IReadOnlyList<StagedModel> List(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var destination = new ModelFolder(home);
        var found = new List<StagedModel>();
        var hardware = LocalCapacity.Detect();
        foreach (var (path, size) in destination.Candidates(token))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var file = LocalFiles.OpenModel(path, token);
                file.RequireOwner();
                if (size != file.Length || !Private(file.Identity)) continue;
                var info = Inspect(file, null, null, hardware, token);
                if (info.Header.Role != GgufRole.Model || redact(info.Model) != info.Model) continue;
                found.Add(new(info.Model, path, size, file.LastWriteTimeUtc));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                // Ignore abandoned or externally altered entries. A new launch always reopens and inspects the chosen file.
            }
        }
        token.ThrowIfCancellationRequested();
        destination.Verify();
        return found.OrderByDescending(row => row.LastWriteTimeUtc).ThenBy(row => row.ModelPath, StringComparer.Ordinal).ToArray();
    }

    internal async Task<StagedModel?> StageAsync(string modelPath, ApprovalHandler approval, CancellationToken token)
    {
        Check();
        Validate(modelPath);
        Validate(home);
        using var source = LocalFiles.OpenModel(modelPath, token);
        var info = Inspect(source, null, null, LocalCapacity.Detect(), token);
        if (info.Header.Role != GgufRole.Model)
            throw new InvalidDataException("Choose a standalone text GGUF. Projectors, adapters and draft heads cannot be staged.");
        Validate(info.Model);
        using var folder = new ModelFolder(home);
        var space = Available(source.Length);
        string digest = source.ReadDigest(token, check: PeriodicCheck(copying: false));
        var target = folder.Target(digest, source.Length);
        folder.CheckVacant(target, token);
        Validate(target);
        Check();
        var request = new ApprovalRequest("local_stage", "Copy this GGUF into the current private profile?", $"""
            Source   {source.Path}
            Destination   {target}
            SHA-256   {digest}
            Size   {Size(source.Length)} ({source.Length:N0} bytes)
            Free disk space   {Size(space)}   •   keep {Size(ReserveBytes)} free
            Local model ID   {info.Model}
            CPU estimate   {FitLabel(info.Fit.State)} at {info.ContextLength:N0} tokens
            Estimated RAM   {Size(info.Fit.RequiredBytes)}   •   budget   {Size(info.Fit.BudgetBytes)}

            The original file stays in place. Hermes copies only this GGUF and never replaces an existing file.
            No download, executable, model launch or provider change. Starting a chat requires a separate review.
            """);
        if (!await approval(request, token).WaitAsync(token).ConfigureAwait(false))
            return null;
        Check();
        Validate(source.Path);
        Validate(target);
        source.Recheck(token);
        folder.CheckVacant(target, token);
        Available(source.Length);
        return await folder.PublishAsync(target, info.Model, source.Length, digest, Copy,
            PeriodicCheck(copying: false), BeforeMove, token).ConfigureAwait(false);

        Task Copy(Stream output)
        {
            if (source.ReadDigest(token, output, PeriodicCheck(copying: true)) != digest)
                throw new IOException("The staged weights do not match the reviewed model.");
            return Task.CompletedTask;
        }

        void Check()
        {
            token.ThrowIfCancellationRequested();
            authorize();
        }

        long Available(long remaining)
        {
            folder.Verify();
            var bytes = (free ?? FreeSpace)(folder.StoragePath);
            if (bytes == null || bytes < checked(remaining + ReserveBytes))
                throw new IOException("Cannot verify enough free space to copy the model and leave 512 MiB available.");
            return bytes.Value;
        }

        Action<long> PeriodicCheck(bool copying)
        {
            long next = 0;
            return offset =>
            {
                if (offset < next) return;
                next = offset + CheckInterval;
                Check();
                if (copying) Available(source.Length - offset);
            };
        }

        void BeforeMove()
        {
            Validate(source.Path);
            Validate(target);
            source.Recheck(token);
            Available(0);
            Check();
        }
    }

    internal static bool Private(LocalFiles.Identity file) => OperatingSystem.IsWindows() ||
        ((UnixFileMode)file.Mode & (UnixFileMode)0xfff) == (UnixFileMode.UserRead | UnixFileMode.UserWrite);

    private void Validate(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > 4096 || value.Any(char.IsControl) || WorkspaceReferences.HasHiddenControls(value) || redact(value) != value)
            throw new ArgumentException("Choose a model file and profile path that can be reviewed without redaction.");
    }

    private static string FitLabel(LocalFitState state) => state switch
    {
        LocalFitState.LikelyFits => "Likely fits",
        LocalFitState.TooLarge => "Exceeds the memory budget",
        LocalFitState.UnsupportedContext => "Unsupported context",
        _ => "Unknown fit"
    };

    private static long? FreeSpace(string path)
    {
        var drive = DriveInfo.GetDrives().Where(d =>
            path.StartsWith(d.Name, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
            (Path.EndsInDirectorySeparator(d.Name) || path.Length == d.Name.Length || path[d.Name.Length] == Path.DirectorySeparatorChar))
            .MaxBy(d => d.Name.Length);
        return drive?.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram ? drive.AvailableFreeSpace : null;
    }
}
