using Hermes.Application;
using Hermes.LocalModels;
using static Hermes.LocalModels.LocalModelInspector;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task<int> ModelCatalogAsync(CancellationToken token)
    {
        const string usage = "Use local catalog [--json], local list [--json] or local stage FILE.gguf.";
        bool stage = _args.Action == "stage";
        if (_args.At(stage ? 3 : 2) != null) throw new ArgumentException(usage);
        foreach (string key in _args.Keys)
        {
            if (key is "home" or "profile" || !stage && key is "json" or "format") continue;
            throw new ArgumentException($"Unsupported local {_args.Action} option --{key}.");
        }
        token.ThrowIfCancellationRequested();
        if (_args.Get("format") is not (null or "text" or "json"))
            throw new ArgumentException("Choose text or JSON.");
        if (_args.Action == "catalog") return PrintCatalog(LocalModelCatalog.Read());
        if (stage && !LocalTerminal)
            throw new ArgumentException("Local staging needs an interactive terminal with input, output and diagnostics attached.");
        string? path = stage ? LocalModelPath(_args.Require(2, usage)) : null;
        var profile = new Profile(_args.Get("home"), _args.Get("profile") ?? "default");
        using var host = new AgentHost(profile, createProvider, reports, createPortal?.Invoke());
        _host = host;
        if (path == null)
        {
            var files = (await host.ListStagedModelsAsync(token)).Select(item => new
            {
                item.Model, fileName = Path.GetFileName(item.ModelPath), item.FileBytes, item.LastWriteTimeUtc
            }).ToArray();
            return Print(files, files.Length == 0 ? "No staged models in this profile." :
                "Private profile models   •   metadata only\n" + string.Join('\n',
                    files.Select(file => $"{file.Model}   {Size(file.FileBytes)}   {file.fileName}")));
        }

        UseEditor();
        diagnostics.WriteLine("Inspecting and hashing the selected GGUF. Press Ctrl+C to cancel.");
        var staged = await host.StageModelAsync(path, (request, ct) =>
            LocalTerminal ? ApproveTerminalSelectionAsync(request, ct) : Task.FromResult(false), token);
        if (staged == null)
            diagnostics.WriteLine("Model import declined.");
        else
            output.WriteLine(Clean($"Staged {staged.Model}   {Size(staged.FileBytes)}\n{staged.ModelPath}"));
        return 0;
    }

    private int PrintCatalog(LocalCatalogReport catalog)
    {
        var lines = new List<string>
        {
            $"Offline GGUF catalog   •   CPU text only   •   RAM budget {Size(catalog.Hardware.BudgetBytes)}",
            catalog.RecommendedId is { } id
                ? $"Recommended   {id}   •   {catalog.RecommendationReason}"
                : "No automatic recommendation at the current memory and speed thresholds."
        };
        foreach (var item in catalog.Models)
        {
            string fit = item.Context is { } context
                ? $"{item.State}   {context:N0} tokens   {Size(item.RequiredBytes)} RAM"
                : "CPU fit unknown";
            string parts = item.RequiresAssembly ? $"   •   {item.FileCount} parts, assemble first" : "";
            string engine = item.MinimumEngine == null ? "" : $"   •   upstream engine {item.MinimumEngine}+";
            lines.Add($"{item.DisplayName}   {item.Quant}   {Size(item.ModelBytes)}{parts}   •   {fit}{engine}");
        }
        lines.Add("Estimates cover all parts. Use local merge FIRST_PART to review assembly. No model is downloaded or started.");
        return Print(catalog, string.Join('\n', lines));
    }
}
