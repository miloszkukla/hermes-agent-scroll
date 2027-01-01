using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Hermes.Core;

namespace Hermes.LocalModels;

/// <summary>One advisory inspection of a user-selected model. No executable is run to read metadata.</summary>
public sealed record LocalModelInfo(string ModelPath, string Model, GgufHeader Header, LocalHardware Hardware,
    LocalModelFit Fit, int ContextLength, int OutputTokens)
{
    public override string ToString() => Model;
}

public static class LocalModelInspector
{
    public static Task<LocalModelInfo> InspectAsync(string modelPath, int? contextLength = null, CancellationToken token = default) =>
        Task.Run(() =>
        {
            using var model = LocalFiles.OpenModel(modelPath, token);
            return Inspect(model, contextLength, null, LocalCapacity.Detect(), token);
        }, token);

    internal static LocalModelInfo Inspect(LocalFile model, int? contextLength, int? outputTokens, LocalHardware hardware,
        CancellationToken token)
    {
        if (contextLength is < 4096 or > 131072)
            throw new ArgumentOutOfRangeException(nameof(contextLength), "Choose a context between 4,096 and 131,072 tokens.");
        using var stream = model.OpenHeader();
        var header = GgufReader.Read(stream, Path.GetFileName(model.Path), token);
        model.Recheck(token);
        return Describe(model.Path, header, hardware, contextLength, outputTokens);
    }

    internal static LocalModelInfo Describe(string modelPath, GgufHeader header, LocalHardware hardware,
        int? contextLength = null, int? outputTokens = null)
    {
        int context = contextLength ?? 8192;
        var fit = LocalCapacity.Estimate(header, hardware, context);
        if (contextLength == null && (header.ContextLength < context || fit.SuggestedContext is > 0 and < 8192))
        {
            context = 4096;
            fit = LocalCapacity.Estimate(header, hardware, context);
        }
        int output = outputTokens ?? 1024;
        if (output < 1 || output > context - 1024)
            throw new ArgumentOutOfRangeException(nameof(outputTokens), "Reserve at least 1,024 context tokens for input.");
        // Do not put an operator's file name or arbitrary model metadata in a URL, launch argument or usage ledger.
        string architecture = new(header.Architecture.Where(char.IsAsciiLetterOrDigit).Take(24).ToArray());
        var metadata = FormattableString.Invariant($"{header.Architecture}\n{header.Name}\n{header.FileBytes}\n{header.TensorCount}");
        var suffix = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(metadata)))[..10];
        string alias = architecture.Length > 0 ? $"gguf-{architecture}-{suffix}" : $"gguf-{suffix}";
        return new(modelPath, alias, header, hardware, fit, context, output);
    }

    public static string Size(long? bytes) => bytes == null ? "Unknown" :
        bytes < 1024 * 1024 ? $"{bytes.Value.ToString("N0", CultureInfo.InvariantCulture)} bytes" :
        bytes < 1024 * 1024 * 1024 ? FormattableString.Invariant($"{bytes / 1048576d:N1} MiB") :
        FormattableString.Invariant($"{bytes / 1073741824d:N2} GiB");

    public static void ValidateLaunch(LocalModelInfo info)
    {
        if (info.Header.Role != GgufRole.Model)
            throw new InvalidDataException("Choose a standalone text model. A projector, adapter or draft head cannot run by itself.");
        if (info.Header.ContextLength < info.ContextLength || info.Fit.State == LocalFitState.UnsupportedContext)
            throw new InvalidOperationException("The selected context exceeds the model limit. Choose a smaller context or another model.");
        if (info.Fit.State == LocalFitState.TooLarge)
            throw new InvalidOperationException("The estimated memory exceeds the available budget. Reduce context, free memory or select a smaller model.");
        if (info.Fit.State == LocalFitState.Unknown && info.ContextLength > 8192)
            throw new InvalidOperationException("The memory requirement is uncertain. Choose a context of 8,192 tokens or less.");
    }

    internal static ApprovalRequest Review(LocalFile executable, LocalModelInfo info)
    {
        var fit = info.Fit;
        string warning = fit.State == LocalFitState.Unknown
            ? "The memory fit is unknown. This process could exhaust available memory." :
            "The memory estimate is advisory. Loading may still fail.";
        return new("local_model", "Start the selected executable for a new private chat?", $"""
            Executable   {executable.Path}
            SHA-256   {executable.Sha256}
            Model file   {info.ModelPath}
            File size   {Size(info.Header.FileBytes)}
            Local model ID   {info.Model}
            CPU context   {info.ContextLength:N0} tokens
            Maximum output   {info.OutputTokens:N0} tokens
            Estimated RAM   {Size(fit.RequiredBytes)}
            RAM budget   {Size(fit.BudgetBytes)}
            {warning}

            Only run a binary and model you trust. This program runs with your account's permissions. Hermes requests CPU execution on loopback and checks a short test reply before opening the chat.

            This chat uses text only. It has no tools, automatic provider switch or automatic restart. Messages and the model ID are saved in this profile. Stopping the process keeps the transcript and leaves your default provider unchanged.
            """);
    }
}
