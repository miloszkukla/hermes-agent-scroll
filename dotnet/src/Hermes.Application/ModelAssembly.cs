using System.Globalization;
using System.Text;
using Hermes.Core;
using Hermes.LocalModels;
using static Hermes.LocalModels.LocalModelInspector;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    /// <summary>Review and assemble a complete local split. Approval never authorizes a model launch.</summary>
    public async Task<StagedModel?> MergeModelAsync(string firstPath, ApprovalHandler approval,
        IProgress<ModelStageProgress>? progress = null, CancellationToken token = default)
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
            return await Task.Run(() => store.MergeAsync(firstPath, approval, progress, ct), ct).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref _stagingModel, 0); }
    }
}

internal sealed partial class ModelStore
{
    internal async Task<StagedModel?> MergeAsync(string firstPath, ApprovalHandler approval,
        IProgress<ModelStageProgress>? progress, CancellationToken token)
    {
        Check();
        Validate(home);
        using var parts = new ModelAssemblySources(firstPath, Validate, token);
        var plan = GgufAssembly.Read(parts.Views, token);
        using var folder = new ModelFolder(home);
        long length = plan.OutputBytes;
        Available(length);
        parts.Hash(false, Phase("Hashing sources", parts.Bytes), token);
        using var preview = new ModelAssemblyDigest(length);
        await plan.WriteAsync(preview, Phase("Planning output", length), token).ConfigureAwait(false);
        string digest = preview.Finish();
        string target = folder.Target(digest, length);
        var info = Describe(target, plan.Header, LocalCapacity.Detect());
        var request = ReviewMerge(parts, info, digest, Available(length));
        VerifyReview();
        folder.CheckVacant(target, token);
        Check();
        bool approved = await approval(request, token).WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!approved) return null;

        Check();
        VerifyReview();
        folder.CheckVacant(target, token);
        Available(length);
        parts.Hash(true, Phase("Rechecking sources", parts.Bytes), token);
        Check();
        VerifyReview();
        folder.CheckVacant(target, token);
        Available(length);
        AssemblyPhase? verifying = null;
        return await folder.PublishAsync(target, info.Model, length, digest, Write,
            VerifyBytes, BeforeMove, token, VerifyHeader).ConfigureAwait(false);

        void Check()
        {
            token.ThrowIfCancellationRequested();
            authorize();
        }

        void VerifyReview()
        {
            Validate(target);
            Validate(info.Model);
            parts.Check(token, Validate);
            if (redact(request.Details) != request.Details)
                throw new ArgumentException("The selected set cannot be reviewed without redaction.");
        }

        long Available(long remaining)
        {
            folder.Verify();
            var bytes = (free ?? FreeSpace)(folder.StoragePath);
            if (bytes == null || bytes < checked(remaining + ReserveBytes))
                throw new IOException("Cannot verify enough free space to assemble the model and leave 512 MiB available.");
            return bytes.Value;
        }

        AssemblyPhase Phase(string name, long size, bool writing = false)
        {
            var phase = new AssemblyPhase(size, offset =>
            {
                progress?.Report(new(name, offset, size));
                Check();
                parts.Check(token);
                if (writing) Available(size - offset);
                else folder.Verify();
            });
            phase.Report(0);
            return phase;
        }

        Task Write(Stream output) => plan.WriteAsync(output, Phase("Assembling model", length, writing: true), token);

        void VerifyBytes(long offset)
        {
            verifying ??= Phase("Verifying model", length);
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
            Available(0);
            Check();
        }
    }

    private static ApprovalRequest ReviewMerge(ModelAssemblySources parts, LocalModelInfo info, string digest, long space)
    {
        var text = new StringBuilder();
        var culture = CultureInfo.InvariantCulture;
        parts.Describe(text);
        text.Append(culture, $"Destination   {info.ModelPath}\nSize   {info.Header.FileBytes:N0} bytes\nSHA-256   {digest}\n\n");
        text.Append(culture, $"Source total   {parts.Bytes:N0} bytes\nFree disk space   {Size(space)}   •   keep {Size(ReserveBytes)} free\n");
        text.Append(culture, $"Local model ID   {info.Model}\nCPU estimate   {FitLabel(info.Fit.State)} at {info.ContextLength:N0} tokens\n");
        text.Append(culture, $"Estimated RAM   {Size(info.Fit.RequiredBytes)}   •   budget   {Size(info.Fit.BudgetBytes)}\n\n");
        text.Append("The original parts stay in place. Hermes writes one private GGUF without replacing any file.\n");
        text.Append("No download, executable, model launch or provider change. Starting a chat requires a separate review.");
        string details = text.ToString();
        if (Encoding.UTF8.GetByteCount(details) > 64 * 1024)
            throw new ArgumentException("The source paths are too long to review together. Choose a shorter local folder.");
        return new("merge_model", "Assemble these GGUF parts into the current private profile?", details);
    }

    private sealed class AssemblyPhase(long total, Action<long> checkpoint) : IProgress<long>
    {
        private long _next;

        public void Report(long value)
        {
            if (value < _next) return;
            _next = value == total ? long.MaxValue : Math.Min(total, value + CheckInterval);
            checkpoint(value);
        }
    }
}
