using Hermes.Application;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task<Preferences?> SetupProviderAsync(Preferences settings, CancellationToken token)
    {
        if (_args.Has("provider") || _args.Has("base-url"))
            return settings;

        var providers = ProviderPreset.All.Select(p => p.Name).Append("custom").ToArray();
        for (int i = 0; i < providers.Length; i++)
            diagnostics.WriteLine($"{i + 1,3}  {providers[i]}");
        diagnostics.Write("Provider name or number (Enter keeps current, q cancels) › ");
        diagnostics.Flush();
        string? value = (await ReadLineAsync(token))?.Trim();
        if (value is null or "q") return null;
        if (value.Length == 0) return settings;
        if (int.TryParse(value, out int index) && index >= 1 && index <= providers.Length)
            value = providers[index - 1];
        settings = Preset(settings, value);
        if (Canonical(value) != "custom") return settings;

        diagnostics.Write("Chat completions base URL (include /v1 if required) › ");
        diagnostics.Flush();
        string? url = (await ReadLineAsync(token))?.Trim();
        if (string.IsNullOrEmpty(url) || url == "q") return null;
        return Endpoint(settings, url);
    }

    private async Task<string?> PickModelAsync(Preferences settings, string current, CancellationToken token)
    {
        if (!CanAsk)
            throw new ArgumentException("Model selection requires an interactive terminal. Use models or model ID.");
        settings.Validate();
        if (settings.BaseUrl != _host.Settings.BaseUrl)
            current = "";

        const int pageSize = 12;
        var models = await DiscoverModelsAsync(settings, token);
        int start = 0;
        var matches = models;
        for (;;)
        {
            int end = Math.Min(matches.Length, start + pageSize);
            if (matches.Length > 0)
            {
                diagnostics.WriteLine($"Models {start + 1}–{end} of {matches.Length}   /text filters, / clears, n/p pages");
                for (int i = start; i < end; i++)
                    diagnostics.WriteLine($"{i + 1,4}  {(matches[i] == current ? "*" : " ")} {Clean(matches[i])}");
            }
            else if (models.Length > 0)
                diagnostics.WriteLine("No matches. Use / to clear the filter.");
            string keep = current.Length > 0 ? $", Enter keeps {Clean(current)}" : "";
            diagnostics.Write($"Model ID or number (q cancels{keep}) › ");
            diagnostics.Flush();
            string? value = (await ReadLineAsync(token))?.Trim();
            if (value is null or "q") return null;
            if (value.Length == 0)
                return current.Length == 0 ? null : current;
            if (models.Length > 0 && value.StartsWith('/'))
            {
                string search = value[1..].Trim();
                matches = models.Where(id => id.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
                start = 0;
                continue;
            }
            if (models.Length > 0 && value is "n" or "p")
            {
                if (value == "n" && end < matches.Length) start += pageSize;
                if (value == "p" && start > 0) start -= pageSize;
                continue;
            }
            if (models.Length > 0 && int.TryParse(value, out int number))
            {
                if (number >= 1 && number <= matches.Length)
                    return matches[number - 1];
                diagnostics.WriteLine("Choose a listed number or prefix a literal ID with =.");
                continue;
            }
            if (value.StartsWith('=')) value = value[1..];
            if (ValidModelId(value)) return value;
            diagnostics.WriteLine("Enter a model ID of up to 512 characters without control characters.");
        }
    }

    private static bool ValidModelId(string id) =>
        id.Length is > 0 and <= 512 && id.Trim() == id && !id.Any(char.IsControl) && Clean(id) == id;

    private async Task<string[]> DiscoverModelsAsync(Preferences settings, CancellationToken token)
    {
        diagnostics.WriteLine($"Looking for models on {new Uri(settings.BaseUrl).Authority}…");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var models = (await _host.ModelsAsync(settings, token: limit.Token)).Where(ValidModelId).ToArray();
            if (models.Length > 0) return models;
            diagnostics.WriteLine("No models were listed. Enter a model ID manually.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            if (settings.KeyVariable.Length != 0 && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(settings.KeyVariable)))
                diagnostics.WriteLine($"Set {settings.KeyVariable} before connecting, or enter a model ID now.");
            else
                diagnostics.WriteLine("The model list is unavailable. Enter a model ID manually or cancel.");
        }
        return [];
    }
}
