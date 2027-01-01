using System.Text.Json;

namespace Hermes.LocalModels;

/// <summary>One pinned upstream build. Validated describes upstream testing. State estimates this host’s CPU text path.</summary>
public sealed record LocalCatalogItem(string Id, string DisplayName, string Description, string Repository, string Quant,
    string FileName, int FileCount, long ModelBytes, long CompanionBytes, int TrainedContext, string? MinimumEngine,
    bool Validated, LocalFitState State, int? Context, long? RequiredBytes, string Detail, bool Recommended,
    string? FitReason, bool Recommendable)
{
    public bool Standalone => FileCount == 1;
}

public sealed record LocalCatalogReport(LocalHardware Hardware, IReadOnlyList<LocalCatalogItem> Models,
    string? RecommendedId, string? RecommendationReason);

public sealed record StagedModel(string Model, string ModelPath, long FileBytes, DateTimeOffset LastWriteTimeUtc)
{
    public override string ToString() => Model;
}

/// <summary>Offline catalog, independent of profile settings, staged files and server availability.</summary>
public static class LocalModelCatalog
{
    private sealed record Choice(LocalCatalogItem Item, int Quality, double Fraction);
    private const double CpuBytesPerSecond = 105e9;
    private const double SpeedFloor = 20;

    public static LocalCatalogReport Read(LocalHardware? hardware = null)
    {
        hardware ??= LocalCapacity.Detect();
        using var data = typeof(LocalModelCatalog).Assembly.GetManifestResourceStream("Hermes.LocalModels.catalog.json")
            ?? throw new InvalidDataException("The bundled model catalog is missing.");
        using var json = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false });
        var root = json.RootElement;
        if (root.GetProperty("schema_version").GetInt32() != 4)
            throw new InvalidDataException("The bundled model catalog is incompatible.");
        var choices = root.GetProperty("models").EnumerateArray().Select(entry => Describe(entry, hardware)).ToArray();
        var resident = choices.Where(c => c.Item.Recommendable && c.Item.State == LocalFitState.LikelyFits).ToArray();
        var winner = resident.Where(c => CpuBytesPerSecond / (c.Item.ModelBytes * c.Fraction) >= SpeedFloor)
            .OrderByDescending(c => c.Quality).ThenBy(c => c.Item.ModelBytes).FirstOrDefault();
        var models = choices.Select(c => c == winner ? c.Item with { Recommended = true } : c.Item).ToArray();
        string? reason = winner == null ? null : resident.Any(c => c.Quality > winner.Quality)
            ? "speed-gated-quality" : "best-quality-resident";
        return new(hardware, Array.AsReadOnly(models), winner?.Item.Id, reason);
    }

    private static Choice Describe(JsonElement entry, LocalHardware hardware)
    {
        string Text(string key) => entry.GetProperty(key).GetString()!;
        int Number(string key, int fallback = 0) => entry.TryGetProperty(key, out var value) ? value.GetInt32() : fallback;
        long Extra(string key) => entry.TryGetProperty(key, out var asset) ? asset.GetProperty("size_bytes").GetInt64() : 0;
        var variant = entry.GetProperty("variants").EnumerateArray().Single();
        var files = variant.GetProperty("files");
        long bytes = files.EnumerateArray().Sum(file => file.GetProperty("size_bytes").GetInt64());
        string filename = Path.GetFileName(files[0].GetProperty("path").GetString()!);
        int training = Number("n_ctx_train");
        bool standalone = files.GetArrayLength() == 1;
        var fit = LocalCapacity.CatalogFit(hardware, standalone, bytes, training, Number("n_vocab"),
            Number("full_layers"), Number("swa_layers"), Number("swa_window"), Number("recurrent_layers"),
            Number("per_layer_f16"), entry.TryGetProperty("architecture", out var arch) ? arch.GetString() : null,
            Number("window_compute_bytes"), Number("runtime_overhead_bytes"));
        var item = new LocalCatalogItem(Text("id"), Text("display_name"), Text("description"), Text("repo"),
            variant.GetProperty("quant").GetString()!, filename, files.GetArrayLength(), bytes, Extra("mmproj") + Extra("mtp_head"),
            training, entry.TryGetProperty("min_engine", out var engine) ? engine.GetString() : null,
            variant.TryGetProperty("validated", out var tested) && tested.GetBoolean(), fit.State, fit.Context,
            fit.RequiredBytes, fit.Detail, false, fit.Reason, standalone &&
            (!entry.TryGetProperty("recommend", out var eligible) || eligible.GetBoolean()));
        return new(item, Number("quality"), entry.TryGetProperty("decode_fraction", out var fraction) ? fraction.GetDouble() : 1);
    }
}

public static partial class LocalCapacity
{
    internal sealed record CatalogEstimate(LocalFitState State, int? Context, long? RequiredBytes, string Detail, string Reason);

    // Price one sequence using the native CPU execution policy. The catalog describes some GPU-only options
    // and companions as well. This host loads all text weights, with f16 KV and no MTP or projector.
    internal static CatalogEstimate CatalogFit(LocalHardware hardware, bool standalone, long weights, int trained,
        int vocabulary, int full, int sliding, int window, int recurrent, int layerBytes, string? architecture,
        int measuredCompute, int measuredOverhead)
    {
        if (!standalone)
            return new(LocalFitState.Unknown, null, null, "Split build. This host requires one standalone GGUF.", "unsupported-split");
        if (trained < MinimumContext || vocabulary <= 0 || full + sliding + recurrent <= 0 || layerBytes <= 0)
            return new(LocalFitState.Unknown, null, null, "The catalog lacks a supported text layout.", "unknown-layout");
        const int floor = 64 * 1024, target = 144 * 1024;
        int maximum = Math.Min(trained, MaximumContext);
        int compute = measuredCompute > 0 ? measuredCompute : architecture == "qwen4exp" ? 46 : 0;
        var overhead = Math.Max(RuntimeBytes, measuredOverhead) + Microbatch * 4L * vocabulary;
        long Need(int context) => checked(weights + overhead + RecurrentLayerBytes * recurrent +
            layerBytes * ((long)full * context + (long)sliding * Math.Min(context, window)) +
            (long)compute * Microbatch * context);

        int selected = Math.Min(floor, maximum);
        long minimum = Need(selected);
        if (hardware.BudgetBytes is not { } budget)
            return new(LocalFitState.Unknown, selected, minimum, "Available RAM could not be verified.", "unknown-memory");
        if (minimum > budget)
            return new(LocalFitState.TooLarge, selected, minimum,
                "This catalog window exceeds the CPU budget. Inspect an existing file to check a smaller context.", "too-large");
        while (selected < maximum)
        {
            int next = Math.Min(maximum, selected * 3 / 2);
            if (Need(next) > budget) break;
            selected = next;
        }
        return new(LocalFitState.LikelyFits, selected, Need(selected),
            "Estimated for one text-only CPU sequence. Check the actual file and engine before launch.",
            selected >= Math.Min(target, trained) ? "best-large-window" : "best-fits");
    }
}
