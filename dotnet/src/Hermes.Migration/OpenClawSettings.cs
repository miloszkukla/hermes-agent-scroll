using System.Text.Json;
using Hermes.Application;
using Hermes.Context;
using Hermes.Runtime;

namespace Hermes.Migration;

/// <summary>Read a portable subset of the default agent. No secret resolution, external includes or executable configuration.</summary>
internal sealed class OpenClawSettings
{
    private readonly JsonElement _root, _defaults, _agent;
    internal string? Workspace => Text(_agent, "workspace") ?? Text(_defaults, "workspace");
    internal string? AgentId => Text(_agent, "id");

    private OpenClawSettings(JsonElement root)
    {
        _root = root;
        var agents = Field(root, "agents");
        _defaults = Field(agents, "defaults");
        var list = Field(agents, "list");
        if (list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0)
        {
            _agent = list.EnumerateArray().FirstOrDefault(agent => Field(agent, "default").ValueKind == JsonValueKind.True);
            if (_agent.ValueKind != JsonValueKind.Object)
                _agent = list.EnumerateArray().FirstOrDefault(agent => Text(agent, "id") == "main");
            if (_agent.ValueKind != JsonValueKind.Object)
                _agent = list[0];
            if (string.IsNullOrEmpty(AgentId))
                throw new InvalidDataException("OpenClaw's default agent needs an ID.");
        }
        if (Field(_agent, "workspace").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String)
            || Field(_defaults, "workspace").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String))
            throw new InvalidDataException("OpenClaw's workspace must be a path.");
    }

    private static JsonElement Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement obj, string name)
    {
        var value = Field(obj, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
    }

    private static int? Number(JsonElement obj, string name)
    {
        var value = Field(obj, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int result) ? result : null;
    }

    internal static OpenClawSettings Parse(string? json, HashSet<string> secrets)
    {
        if (json == null)
            return new(default);
        try
        {
            var root = JsonElement.Parse(json, new JsonDocumentOptions
            {
                MaxDepth = 32, AllowDuplicateProperties = false,
                AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
            });
            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonException();
            CollectSecrets(root, secrets);
            return new(root);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidDataException("Invalid OpenClaw configuration. Use a single JSON object with unique property names.");
        }
    }

    private static void CollectSecrets(JsonElement node, HashSet<string> secrets, bool sensitive = false)
    {
        if (node.ValueKind == JsonValueKind.Array)
            foreach (var child in node.EnumerateArray())
                CollectSecrets(child, secrets, sensitive);
        else if (node.ValueKind == JsonValueKind.Object)
            foreach (var property in node.EnumerateObject())
            {
                string key = property.Name.Replace("-", "").Replace("_", "").ToLowerInvariant();
                // SecretRef describes how a different application would obtain a secret.
                // Its ordinary labels ("env", "default") are not credential literals.
                if (sensitive && key is "source" or "provider" && Text(node, "source") is "env" or "file" or "exec")
                    continue;
                bool mask = key is "env" or "headers" or "authorization" or "cookie" or "credentials" or
                    "privatekey" or "passphrase" or "key" or "secrets" or "signingkey" or "accesskey" ||
                    key.EndsWith("password", StringComparison.Ordinal) || key.EndsWith("secret", StringComparison.Ordinal) ||
                    key.EndsWith("apikey", StringComparison.Ordinal) || key.EndsWith("token", StringComparison.Ordinal);
                CollectSecrets(property.Value, secrets, sensitive || mask);
            }
        else if (node.ValueKind == JsonValueKind.String && node.GetString() is { } value && sensitive)
        {
            if (!string.IsNullOrWhiteSpace(value))
                secrets.Add(value.Trim());
            if (value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                secrets.Add(value[7..].Trim());
            if (secrets.Count > 256)
                throw new InvalidDataException("OpenClaw configuration contains too many sensitive fields for safe import.");
        }
    }

    internal (string? Provider, Preferences Settings) Provider(HashSet<string> secrets, List<string> warnings)
    {
        var definition = Field(_agent, "model");
        if (definition.ValueKind == JsonValueKind.Undefined)
            definition = Field(_defaults, "model");
        string? primary = definition.ValueKind == JsonValueKind.String
            ? definition.GetString()?.Trim() : Text(definition, "primary");
        var providers = Field(Field(_root, "models"), "providers");
        if (string.IsNullOrEmpty(primary))
            return Unsupported();

        int split = primary.IndexOf('/');
        string provider, model;
        if (split > 0)
        {
            provider = primary[..split];
            model = primary[(split + 1)..];
        }
        else if (providers.ValueKind == JsonValueKind.Object && providers.EnumerateObject().Count() == 1)
        {
            provider = providers.EnumerateObject().First().Name;
            model = primary;
        }
        else
            return Unsupported();

        var declared = Field(providers, provider);
        if (providers.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object) ||
            declared.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object) ||
            providers.ValueKind == JsonValueKind.Object && providers.EnumerateObject().Any(item =>
                item.Name != provider && item.Name.Equals(provider, StringComparison.OrdinalIgnoreCase)) ||
            !PortableAuth(provider, declared) || model.Length is < 1 or > 256 ||
            model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or ':' or '/' or '@' or '+')) ||
            SecretRedactor.Redact(primary, secrets) != primary)
            return Unsupported();

        var preset = ProviderPreset.All.FirstOrDefault(p =>
            p.Name.Replace(" ", "").Equals(provider, StringComparison.OrdinalIgnoreCase) ||
            p.Name.Replace(" ", "-").Equals(provider, StringComparison.OrdinalIgnoreCase));
        if (Field(declared, "baseUrl").ValueKind != JsonValueKind.Undefined)
        {
            string? endpoint = Text(declared, "baseUrl")?.TrimEnd('/');
            if (endpoint == null || SecretRedactor.Redact(endpoint, secrets) != endpoint)
                return Unsupported();
            if (endpoint != preset?.BaseUrl)
                preset = PortableSettings.LocalEndpoint(endpoint)
                    ? new ProviderPreset("Local", ProviderKind.ChatCompletions, endpoint, "") : null;
        }
        if (preset == null || preset.KeyVariable.Length > 0 && Text(declared, "auth") == "none")
            return Unsupported();

        if (Field(declared, "apiType").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.String) ||
            Field(declared, "api").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.String))
            return Unsupported();
        var protocol = (Text(declared, "apiType") ?? Text(declared, "api")) switch
        {
            "openai" or "openai-completions" => ProviderKind.ChatCompletions,
            "openai-responses" => ProviderKind.Responses,
            "anthropic" or "anthropic-messages" => ProviderKind.Anthropic,
            null => preset.Kind,
            _ => (ProviderKind?)null
        };
        if (protocol == null)
            return Unsupported();
        var result = new Preferences
        {
            Protocol = protocol.Value, BaseUrl = preset.BaseUrl, KeyVariable = preset.KeyVariable, Model = model,
            Effort = Text(_defaults, "thinkingDefault") switch
            {
                "always" or "high" or "xhigh" => "high",
                "auto" or "medium" or "adaptive" => "medium",
                "off" or "low" or "none" or "minimal" => "low",
                _ => null
            }
        };
        var models = Field(declared, "models");
        var match = models.ValueKind == JsonValueKind.Array
            ? models.EnumerateArray().FirstOrDefault(item => Text(item, "id") == model) : default;
        if ((Number(_defaults, "contextTokens") ?? Number(match, "contextWindow")) is int context &&
            context is >= 4096 and <= 10_000_000)
            result = result with { ContextWindow = context, OutputTokens = Math.Min(result.OutputTokens, context / 2) };
        if (Number(match, "maxTokens") is int output && output > 0 && output < result.ContextWindow)
            result = result with { OutputTokens = output };
        if (Number(_defaults, "timeoutSeconds") is int timeout && timeout > 0)
            result = result with { MaxIterations = Math.Clamp(timeout / 10, 1, 200) };
        if (preset.KeyVariable.Length > 0)
            warnings.Add($"Set {preset.KeyVariable} separately for this provider. Credentials are excluded from migration.");
        return (preset.Name, result);

        (string?, Preferences) Unsupported()
        {
            warnings.Add("The OpenClaw model or provider was not portable. Choose a provider and model in the new profile.");
            return (null, new());
        }
    }

    private bool PortableAuth(string provider, JsonElement declared)
    {
        // Never translate a subscription login into an API-key charge.
        if (Field(declared, "auth").ValueKind != JsonValueKind.Undefined &&
            Text(declared, "auth") is not ("api-key" or "api_key" or "none"))
            return false;
        var profiles = Field(Field(_root, "auth"), "profiles");
        if (profiles.ValueKind == JsonValueKind.Object)
            foreach (var entry in profiles.EnumerateObject())
                if (string.Equals(Text(entry.Value, "provider") ?? entry.Name.Split(':')[0], provider, StringComparison.OrdinalIgnoreCase)
                    && Text(entry.Value, "mode") is not ("api_key" or "api-key"))
                    return false;
        return true;
    }
}
