using System.Text.Json;

namespace Hermes.Runtime;

/// <summary>Inspect only fields the current adapter can emit. No client, lookup or network activity.</summary>
public static class ProviderReasoning
{
    public static string? Describe(ProviderOptions options)
    {
        if (options.ReasoningEffort is not ("none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max"))
            return null;
        string host = new Uri(options.BaseUrl).IdnHost.TrimEnd('.');
        string model = options.Model.ToLowerInvariant();
        if (host == "api.openai.com")
        {
            if (model.StartsWith("gpt-4", StringComparison.Ordinal)) return null;
            if (options.ReasoningEffort == "minimal" && options.Kind == ProviderKind.Responses) return null;
            if (options.ReasoningEffort == "max" && !model.StartsWith("gpt-5.6", StringComparison.Ordinal) &&
                !model.StartsWith("gpt-6", StringComparison.Ordinal)) return null;
            if (options.ReasoningEffort is "none" or "minimal" &&
                (model.Contains("astra", StringComparison.Ordinal) || model.StartsWith("gpt-6.1-sol", StringComparison.Ordinal)))
                return null;
        }

        // Derive the preview from the same serializer used at dispatch. In particular,
        // a verbosity-only request or a silent omission cannot fulfill an effort command.
        var request = ProviderRequest.Create(options with { ApiKey = null }, [], []);
        if (request.TryGetValue("reasoning_effort", out var direct) && direct is string level && level != "default")
            return "reasoning_effort = " + level;
        foreach (var field in new[] { "reasoning", "output_config" })
            if (request.TryGetValue(field, out var item))
                return field + ".effort = " + JsonSerializer.SerializeToElement(item).GetProperty("effort").GetString();
        if (!request.TryGetValue("thinking", out var value)) return null;
        var thinking = JsonSerializer.SerializeToElement(value);
        if (thinking.GetProperty("type").GetString() == "disabled") return "thinking disabled";
        return thinking.TryGetProperty("budget_tokens", out var tokens) ? $"thinking budget = {tokens.GetInt32()} tokens" : null;
    }
}
