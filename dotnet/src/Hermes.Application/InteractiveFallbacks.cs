using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    private FallbackChatProvider? InteractiveFallbacks(Preferences settings, IChatProvider provider,
        ProviderOptions primary, TurnCallbacks callbacks)
    {
        if (callbacks.Approve is not { } approve || settings.Fallbacks == null) return null;
        var candidates = new List<ProviderOptions>();
        var variables = new List<string>();
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        string first = FallbackEndpoint.Normalize(primary.BaseUrl);
        if (!string.IsNullOrEmpty(primary.ApiKey)) keys[primary.ApiKey.Trim()] = first;
        foreach (var route in settings.Fallbacks.Routes())
        {
            string target = FallbackEndpoint.Normalize(route.BaseUrl);
            if (first == target && primary.Model == route.Model) continue;
            var key = route.KeyVariable.Length == 0 ? null : Environment.GetEnvironmentVariable(route.KeyVariable);
            if (route.KeyVariable.Length != 0 && string.IsNullOrWhiteSpace(key))
            {
                callbacks.Warning?.Invoke($"Skipping fallback {route.Model}. Set {route.KeyVariable} to enable it.");
                continue;
            }
            if (key != null)
            {
                if (keys.TryGetValue(key.Trim(), out var existing) && existing != target)
                {
                    callbacks.Warning?.Invoke($"Skipping fallback {route.Model}. Use a separate credential for this endpoint.");
                    continue;
                }
                keys[key.Trim()] = target;
            }
            variables.Add(route.KeyVariable);
            candidates.Add(new(route.Protocol, route.BaseUrl, route.Model, key, settings.OutputTokens));
        }
        if (candidates.Count == 0) return null;

        void Check(int index)
        {
            var route = candidates[index];
            lock (_settingsLock)
            {
                if (_settings with { LastSession = settings.LastSession } != settings ||
                    variables[index].Length != 0 && Environment.GetEnvironmentVariable(variables[index]) != route.ApiKey)
                    throw new InvalidOperationException("The selected provider settings changed. Review them and try again.");
                if (route.ApiKey != null) _apiPin?.CheckSecrets([route.ApiKey]);
            }
        }

        async Task<bool> Confirm(int index, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Check(index);
            var route = candidates[index];
            var request = new ApprovalRequest("provider_fallback", "Use a different model for the rest of this turn?",
                $"Model   {route.Model}\nEndpoint   {new Uri(route.BaseUrl).AbsoluteUri}\nProtocol   {route.Kind}\n" +
                $"Credential   {(variables[index].Length == 0 ? "None" : variables[index])}\n\n" +
                "The previous provider could not complete the request. This endpoint will receive the active conversation, " +
                "including instructions, tool results and attachments. It may charge for usage. " +
                "The next turn will start with your original provider.");
            if (!await approve(request, token).ConfigureAwait(false)) return false;
            token.ThrowIfCancellationRequested();
            Check(index);
            callbacks.Warning?.Invoke($"Using {route.Model} for the rest of this turn.");
            return true;
        }

        // Fallback endpoints use their own environment variables. Device grants
        // and temporary primary credentials must never flow to this factory.
        return new(provider, primary.Model, candidates, _createProvider, Confirm);
    }
}
