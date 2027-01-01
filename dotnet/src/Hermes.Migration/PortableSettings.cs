using System.Globalization;
using Hermes.Application;
using Hermes.Context;
using Hermes.Runtime;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Hermes.Migration;

/// <summary>Allowlisted scalar settings only. No expansion of variables, YAML types, aliases or config includes.</summary>
internal static class PortableSettings
{
    internal static (string? Provider, Preferences Settings) Read(string config, HashSet<string> secrets, List<string> warnings)
    {
        YamlMappingNode root;
        try
        {
            ValidateYaml(config);
            var yaml = new YamlStream();
            yaml.Load(new StringReader(config));
            if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode mapping)
                throw new InvalidDataException();
            root = mapping;
            CollectSecrets(root, secrets);
        }
        catch (Exception ex) when (ex is YamlException or ArgumentException or InvalidDataException)
        {
            warnings.Add("The provider configuration uses unsupported or invalid YAML. Configure a model in the new profile.");
            return (null, new());
        }

        string? Value(string section, string name)
        {
            if (root.Children.TryGetValue(section, out var item) && item is YamlMappingNode group &&
                group.Children.TryGetValue(name, out var value) && value is YamlScalarNode scalar)
                return scalar.Value?.Trim() is { Length: > 0 } text ? text : null;
            return null;
        }

        string? model = Value("model", "default") ?? Value("model", "model");
        string provider = Value("model", "provider")?.ToLowerInvariant() ?? "auto";
        string? endpoint = Value("model", "base_url")?.TrimEnd('/');
        var preset = ProviderPreset.All.FirstOrDefault(p => p.Name.Replace(" ", "").Equals(provider, StringComparison.OrdinalIgnoreCase));
        if (endpoint != null && preset?.BaseUrl != endpoint)
        {
            // Neither bind an operator's API key to an arbitrary host nor
            // silently convert a subscription-based route to a billed API.
            preset = provider is "auto" or "custom"
                ? ProviderPreset.All.FirstOrDefault(p => p.BaseUrl.Equals(endpoint, StringComparison.Ordinal))
                : null;
            if (preset == null && provider is "auto" or "custom" or "ollama" or "lmstudio" or "vllm" or "llamacpp"
                && LocalEndpoint(endpoint))
                preset = new ProviderPreset("Local", ProviderKind.ChatCompletions, endpoint, "");
        }

        if (preset == null)
        {
            warnings.Add("No portable provider endpoint was found. Choose a provider and model in the new profile.");
            return (null, new());
        }
        if (model != null && (model.Length > 256 || model.Any(c => !char.IsAsciiLetterOrDigit(c) &&
            c is not ('_' or '-' or '.' or ':' or '/' or '@' or '+')) || SecretRedactor.Redact(model, secrets) != model))
        {
            warnings.Add("The model ID was not portable. Choose a model before chatting.");
            model = null;
        }
        var settings = new Preferences
        {
            BaseUrl = preset.BaseUrl, KeyVariable = preset.KeyVariable, Model = model ?? "",
            Protocol = Value("model", "api_mode") switch
            {
                "chat_completions" => ProviderKind.ChatCompletions,
                "codex_responses" or "responses" => ProviderKind.Responses,
                "anthropic_messages" => ProviderKind.Anthropic,
                _ => preset.Kind
            }
        };
        if (int.TryParse(Value("model", "context_length"), NumberStyles.None, CultureInfo.InvariantCulture,
            out int context) && context is >= 4096 and <= 10_000_000)
            settings = settings with { ContextWindow = context, OutputTokens = Math.Min(settings.OutputTokens, context / 2) };
        if (int.TryParse(Value("agent", "max_turns"), NumberStyles.None, CultureInfo.InvariantCulture,
            out int turns) && turns is > 0 and <= 500)
            settings = settings with { MaxIterations = turns };
        var effort = Value("agent", "reasoning_effort");
        if (effort is "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max")
            settings = settings with { Effort = effort };
        if (preset.KeyVariable.Length > 0)
            warnings.Add($"Set {preset.KeyVariable} separately for this provider. Credentials are excluded from migration.");
        return (preset.Name, settings);
    }

    internal static bool LocalEndpoint(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        uri.Host is "localhost" or "127.0.0.1" or "[::1]" && uri.Query.Length == 0 &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        uri.AbsoluteUri.TrimEnd('/') == address && uri.AbsolutePath.TrimEnd('/') is "" or "/v1" or "/api/v1";

    internal static void ValidateYaml(string config)
    {
        var parser = new Parser(new StringReader(config));
        int depth = 0, events = 0;
        while (parser.MoveNext())
        {
            if (++events > 50_000 || parser.Current is AnchorAlias ||
                parser.Current is NodeEvent node && (!node.Anchor.IsEmpty || !node.Tag.IsEmpty))
                throw new InvalidDataException();
            if (parser.Current is MappingStart or SequenceStart && ++depth > 32)
                throw new InvalidDataException();
            if (parser.Current is MappingEnd or SequenceEnd)
                depth--;
        }
    }

    private static void CollectSecrets(YamlNode node, HashSet<string> secrets)
    {
        if (node is YamlSequenceNode list)
        {
            foreach (var child in list.Children)
                CollectSecrets(child, secrets);
        }
        else if (node is YamlMappingNode mapping)
        {
            foreach (var pair in mapping.Children)
            {
                if (pair.Key is YamlScalarNode key && pair.Value is YamlScalarNode { Value.Length: > 0 } scalar)
                {
                    string name = (key.Value ?? "").ToLowerInvariant().Replace('-', '_');
                    if (name is "api_key" or "password" or "token" or "secret" or "authorization" or "cookie" ||
                        name.EndsWith("_key", StringComparison.Ordinal) || name.EndsWith("_token", StringComparison.Ordinal) ||
                        name.EndsWith("_secret", StringComparison.Ordinal))
                        secrets.Add(scalar.Value);
                }
                else
                    CollectSecrets(pair.Value, secrets);
            }
        }
    }
}
