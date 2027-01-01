using System.Runtime.InteropServices;
using System.Text;
using Hermes.Core;
using Hermes.LocalModels;
using static Hermes.LocalModels.LocalModelInspector;

namespace Hermes.Application;

internal sealed partial class ModelStore
{
    internal static bool HubSplitSupported => OperatingSystem.IsWindows() ||
        OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    // Every tensor needs at least 32 descriptor bytes. Later parts can use less
    // padding than the first part's alignment will require in the final file.
    internal static long HubOutputAllowance(long bytes) => Math.Min(GgufReader.MaxFileBytes,
        checked(bytes + GgufReader.MaxHeaderBytes + Math.Min(bytes / 32, GgufReader.MaxTensors) * (GgufReader.MaxAlignment - 1)));

    // The host has approved this exact manifest and holds the destination pin for the entire transfer.
    // These sources never acquire model-library names. The assembled digest gets an independent review.
    internal async Task<StagedModel?> PublishHubSplitAsync(ModelFolder folder, HubBuild build, IHubTransport transport,
        ApprovalHandler approval, IProgress<ModelStageProgress>? progress, CancellationToken token)
    {
        if (!HubSplitSupported) throw new PlatformNotSupportedException("Private split downloads are unavailable on this system.");
        Check();
        Validate(home);
        ValidateHubParts(build);
        string manifest = HubNames.Manifest(build);
        void CheckRequest()
        {
            if (redact(manifest) != manifest)
                throw new InvalidOperationException("The selected download cannot be reviewed without redaction.");
        }
        using var parts = new HubParts();
        long allowance = HubOutputAllowance(build.Bytes);
        Space(build.Bytes + allowance);
        foreach (var _ in build.Members)
        {
            Check();
            parts.Allocate(folder);
        }

        long done = 0;
        var download = Phase("Downloading parts", build.Bytes, offset => build.Bytes - offset + allowance);
        for (int i = 0; i < build.Members.Count; i++)
        {
            var member = build.Members[i];
            Space(build.Bytes - done + allowance);
            long reported = 0;
            using (var output = parts.Writer(i, member.Bytes, Check))
            {
                void Received(long bytes)
                {
                    if (!output.CanWrite || bytes < reported || bytes != output.Length)
                        throw new InvalidDataException("A GGUF part did not match the reviewed transfer.");
                    reported = bytes;
                    download.Report(done + bytes);
                }
                await transport.CopyAsync(build, member, output, Check, Received, token, CheckRequest).WaitAsync(token).ConfigureAwait(false);
                output.Seal();
            }
            Check();
            parts.Complete(i, member.Bytes);
            done += member.Bytes;
            download.Report(done);
        }

        parts.Verify(build, Phase("Verifying parts", build.Bytes, _ => allowance), token);
        var plan = GgufAssembly.Read(parts.Views, token);
        long length = plan.OutputBytes;
        using var preview = new ModelAssemblyDigest(length);
        await plan.WriteAsync(preview, Phase("Planning output", length, _ => length), token).ConfigureAwait(false);
        string digest = preview.Finish();
        string target = folder.Target(digest, length);
        var info = Describe(target, plan.Header, LocalCapacity.Detect());
        var request = ReviewHubAssembly(build, info, digest, Space(length));
        VerifyReview();
        folder.CheckVacant(target, token);
        Check();
        bool approved = await approval(request, token).WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!approved) return null;

        VerifyReview();
        folder.CheckVacant(target, token);
        parts.Verify(build, Phase("Rechecking parts", build.Bytes, _ => length), token);
        VerifyReview();
        folder.CheckVacant(target, token);
        Space(length);
        AssemblyPhase? verifying = null;
        return await folder.PublishAsync(target, info.Model, length, digest, Write, VerifyBytes, BeforeMove, token, VerifyHeader)
            .ConfigureAwait(false);

        void Check()
        {
            token.ThrowIfCancellationRequested();
            authorize();
            folder.VerifyHubFolder(home);
        }

        long Space(long remaining)
        {
            Check();
            var bytes = (free ?? FreeSpace)(folder.StoragePath);
            if (bytes == null || bytes < checked(remaining + ReserveBytes))
                throw new IOException("Cannot verify enough free space for the parts, assembled model and 512 MiB reserve.");
            return bytes.Value;
        }

        AssemblyPhase Phase(string name, long size, Func<long, long> remaining)
        {
            var phase = new AssemblyPhase(size, offset =>
            {
                progress?.Report(new(name, offset, size));
                parts.Check();
                Space(remaining(offset));
            });
            phase.Report(0);
            return phase;
        }

        void VerifyReview()
        {
            Check();
            parts.Check();
            Validate(target);
            Validate(info.Model);
            if (redact(request.Details) != request.Details)
                throw new ArgumentException("The selected GGUF set cannot be reviewed without redaction.");
        }

        Task Write(Stream output) => plan.WriteAsync(output, Phase("Assembling model", length, offset => length - offset), token);

        void VerifyBytes(long offset)
        {
            verifying ??= Phase("Verifying model", length, _ => 0);
            verifying.Report(offset);
        }

        void VerifyHeader(Stream data)
        {
            plan.ValidateOutput(data, token);
            verifying!.Report(length);
        }

        void BeforeMove()
        {
            VerifyReview();
            Space(0);
            Check();
        }
    }

    private void ValidateHubParts(HubBuild build)
    {
        if (build.Members.Count is < 2 or > GgufAssembly.MaxParts || build.Bytes is <= 0 or > GgufReader.MaxFileBytes ||
            !HubNames.Repository(build.Repository) || !HubNames.Commit(build.Commit) || !HubNames.ModelPath(build.FirstPath) ||
            build.FirstPath.Length <= 20)
            throw new ArgumentException("Choose a complete, numbered GGUF split from one pinned repository.");
        string stem = build.FirstPath[..^20];
        for (int i = 0; i < build.Members.Count; i++)
        {
            var expected = FormattableString.Invariant($"{stem}-{i + 1:D5}-of-{build.Members.Count:D5}.gguf");
            var member = build.Members[i];
            if (member.Path != expected || member.Bytes < 24 || !HubNames.Path(member.Path) || !HubNames.Digest(member.Sha256))
                throw new ArgumentException("Each GGUF part must have an ordered name, size and SHA-256.");
        }
        var manifest = HubNames.Manifest(build);
        if (redact(manifest) != manifest)
            throw new ArgumentException("The selected GGUF set cannot be reviewed without redaction.");
    }

    private static ApprovalRequest ReviewHubAssembly(HubBuild build, LocalModelInfo info, string digest, long space)
    {
        long length = info.Header.FileBytes;
        long peak = checked(build.Bytes + length);
        var details = FormattableString.Invariant($"""
            {HubNames.Manifest(build)}

            Destination   {info.ModelPath}
            Assembled size   {length} bytes
            Assembled SHA-256   {digest}
            Temporary parts   {build.Bytes} bytes
            Peak disk use   {peak} bytes for parts and output
            Currently free   {Size(space)}   •   keep {Size(ReserveBytes)} free
            Local model ID   {info.Model}
            CPU estimate   {FitLabel(info.Fit.State)} at {info.ContextLength:N0} tokens
            Estimated RAM   {Size(info.Fit.RequiredBytes)}   •   budget   {Size(info.Fit.BudgetBytes)}

            RAM needs vary by runtime. Leave room for other applications.
            The parts are private temporary files. Hermes discards them when this operation ends, including on decline.
            Check the publisher and license. These third-party weights and source digests can come from the same publisher.
            Approval saves one private GGUF without replacing any file. No further download, launch or provider change.
            """);
        if (Encoding.UTF8.GetByteCount(details) > 32 * 1024 || details.Count(c => c == '\n') >= 128)
            throw new ArgumentException("The split model review is too large to display safely.");
        return new("local_merge", "Save this assembled GGUF to the current private profile?", details);
    }
}
