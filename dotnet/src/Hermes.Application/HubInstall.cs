using Hermes.Core;
using Hermes.LocalModels;
using static Hermes.LocalModels.LocalModelInspector;

namespace Hermes.Application;

internal sealed partial class ModelStore
{
    internal async Task<StagedModel?> InstallHubAsync(HubBuild build, IHubTransport transport, ApprovalHandler approval,
        IProgress<ModelStageProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        authorize();
        Validate(home);
        if (!HubNames.Repository(build.Repository) || !HubNames.Commit(build.Commit) || build.Members.Count is < 1 or > GgufAssembly.MaxParts ||
            build.Bytes is <= 0 or > GgufReader.MaxFileBytes || !HubNames.ModelPath(build.FirstPath) ||
            build.Members.Any(m => !HubNames.Path(m.Path) || !HubNames.Digest(m.Sha256) || m.Bytes < 24))
            throw new InvalidDataException("A verified, complete public GGUF selection is required.");
        if (build.Split && !HubSplitSupported)
            throw new PlatformNotSupportedException("Private split downloads are unavailable on this system. Assemble existing local files instead.");
        using var folder = new ModelFolder(home);
        long peak = build.Split ? checked(build.Bytes + HubOutputAllowance(build.Bytes)) : build.Bytes;
        var member = build.Members[0];
        string target = folder.Target(member.Sha256, member.Bytes);
        string destination = build.Split ? Path.GetDirectoryName(target)! : target;
        Validate(destination);
        CheckTarget();
        long available = Space(peak);
        string next = build.Split
            ? "Keep the parts temporarily. Review the assembled file and its SHA-256 separately before saving."
            : "Verify the content and GGUF structure, then save the file without replacing an existing copy.";
        var request = new ApprovalRequest("local_download", "Download this public GGUF into the current profile?", $"""
            {HubNames.Manifest(build)}

            Destination   {destination}
            Download   {Size(build.Bytes)} ({build.Bytes:N0} bytes in {build.Members.Count} files)
            Estimated peak disk   {Size(peak)}   ·   free now   {Size(available)}   ·   keep {Size(ReserveBytes)} free
            {build.Fit}

            Contact huggingface.co and its model delivery host us.aws.cdn.hf.co without signing in.
            The hosts can see your IP address and file selection. Transfers use your network and disk.
            Verify the publisher and license. A matching hash checks the bytes, not whether a model is safe.
            {next}
            No engine installation, model launch or provider change.
            """);
        Confirm();
        if (!await approval(request, token).WaitAsync(token).ConfigureAwait(false)) return null;
        Confirm();
        CheckTarget();
        Space(peak);
        if (build.Split)
            return await PublishHubSplitAsync(folder, build, transport, approval, progress, token).ConfigureAwait(false);

        LocalModelInfo? inspected = null;
        var downloading = new AssemblyPhase(build.Bytes, offset =>
        {
            progress?.Report(new("Downloading model", offset, build.Bytes));
            Space(build.Bytes - offset);
        });
        var verifying = new AssemblyPhase(build.Bytes, offset =>
        {
            progress?.Report(new("Verifying model", offset, build.Bytes));
            Space(0);
        });
        var staged = await folder.PublishAsync(target, "", build.Bytes, member.Sha256, Copy,
            verifying.Report, BeforePublish, token, InspectDownload).ConfigureAwait(false);
        return staged with { Model = inspected!.Model };

        void Check()
        {
            token.ThrowIfCancellationRequested();
            authorize();
            folder.Verify();
        }

        void Confirm()
        {
            Check();
            if (redact(request.Details) != request.Details)
                throw new InvalidOperationException("The selected download cannot be reviewed without redaction.");
        }

        void CheckTarget()
        {
            if (!build.Split) folder.CheckVacant(target, token);
            else if (folder.Candidates(token).Count >= 64)
                throw new IOException("The profile already contains 64 managed GGUF files.");
        }

        long Space(long bytes)
        {
            Check();
            var value = (free ?? FreeSpace)(folder.StoragePath);
            if (value == null || value < checked(bytes + ReserveBytes))
                throw new IOException("Cannot verify enough free space for this download and a 512 MiB reserve.");
            return value.Value;
        }

        async Task Copy(Stream output)
        {
            downloading.Report(0);
            await transport.CopyAsync(build, member, output, Check, downloading.Report, token, Confirm).ConfigureAwait(false);
            if (output.Length != build.Bytes) throw new InvalidDataException("Incomplete GGUF download.");
            downloading.Report(build.Bytes);
            verifying.Report(0);
        }

        void InspectDownload(Stream stream)
        {
            var header = GgufReader.Read(stream, Path.GetFileName(member.Path), token);
            if (header.Role != GgufRole.Model || header.FileBytes != build.Bytes)
                throw new InvalidDataException("Choose a supported standalone text model.");
            inspected = Describe(target, header, LocalCapacity.Detect());
            Validate(inspected.Model);
            verifying.Report(build.Bytes);
        }

        void BeforePublish()
        {
            if (inspected == null) throw new InvalidDataException("The GGUF could not be verified.");
            Confirm();
            Space(0);
        }
    }
}
