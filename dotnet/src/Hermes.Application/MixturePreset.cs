using Hermes.Context;

namespace Hermes.Application;

/// <summary>Operator-selected routes for a single tool-free turn. Credentials are never part of a preset.</summary>
public sealed record MixturePreset(FallbackEndpoint First, FallbackEndpoint Second, FallbackEndpoint Aggregator,
    FallbackEndpoint? Third = null)
{
    public IEnumerable<FallbackEndpoint> Advisors()
    {
        yield return First;
        yield return Second;
        if (Third != null) yield return Third;
    }

    public IEnumerable<FallbackEndpoint> Routes()
    {
        foreach (var route in Advisors()) yield return route;
        yield return Aggregator;
    }
}

public sealed class MixtureLabels
{
    private readonly string[] _secrets;

    internal MixtureLabels(IEnumerable<string> known) =>
        _secrets = known.Where(value => !string.IsNullOrEmpty(value)).Distinct().ToArray();

    public string Visible(string text) => WorkspaceReferences.HasHiddenControls(text)
        ? "Label withheld" : SecretRedactor.Redact(text, _secrets);

    public string DescribeRoute(string model, string origin, string routeId)
    {
        if (model.Length is 0 or > 256 || model.Any(char.IsWhiteSpace) || WorkspaceReferences.HasHiddenControls(model))
            model = "Unknown model";
        if (origin.Length > 2048 || !Uri.TryCreate(origin, UriKind.Absolute, out var url) ||
            url.Scheme is not ("https" or "http") || url.UserInfo.Length != 0 ||
            url.GetLeftPart(UriPartial.Authority) != origin || WorkspaceReferences.HasHiddenControls(origin))
            origin = "Origin withheld";
        var fingerprint = routeId.Length == 64 && routeId.All(char.IsAsciiHexDigit) && !_secrets.Any(routeId.Contains)
            ? " [" + routeId[..12] + "]" : "";
        return Visible($"{model}   ·   {origin}{fingerprint}");
    }
}

public sealed partial class MixtureSettings
{
    public MixtureLabels Labels(MixturePreset? preset) => new(_known().Concat(preset == null ? [] : CredentialValues(preset)));

    public static void Validate(MixturePreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var route in preset.Routes())
        {
            if (route == null || !Enum.IsDefined(route.Protocol) || route.KeyVariable == null ||
                route.KeyVariable.Length > 128 || string.IsNullOrWhiteSpace(route.Model) || route.Model.Length > 256 ||
                string.IsNullOrWhiteSpace(route.BaseUrl) || route.BaseUrl.Length > 2048 ||
                route.BaseUrl.IndexOfAny(['?', '#', '@', '%', ';', '&', '=']) >= 0)
                throw InvalidFields();
            try { route.Validate(); }
            catch (ArgumentException) { throw InvalidFields(); }
            if (!Uri.IsWellFormedUriString(route.BaseUrl, UriKind.Absolute) || route.BaseUrl.Split('/').Any(s => s is "." or "..") ||
                route.Model.Any(char.IsWhiteSpace) || route.Model.Any(char.IsSurrogate) ||
                route.Model.IndexOfAny(['?', '#', '=', '\\']) >= 0)
                throw InvalidFields();

            if (route.KeyVariable.Length == 0) continue;
            var url = FallbackEndpoint.Normalize(route.BaseUrl);
            if (variables.TryGetValue(route.KeyVariable, out var previous) && previous != url)
                throw new ArgumentException("Choose separate key variables for different provider URLs.");
            variables[route.KeyVariable] = url;
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!preset.Advisors().All(route => names.Add(route.Model)))
            throw new ArgumentException("Choose a different model for each advisor.");
        CheckSecrets(preset, []);

        static ArgumentException InvalidFields() =>
            new("Choose a transport, an HTTPS or loopback HTTP provider URL, a model ID and an optional environment variable name. " +
                "Remove credentials, query strings, fragments and hidden characters.");
    }

    private static IEnumerable<string> CredentialValues(MixturePreset preset) =>
        preset.Routes().Where(r => r.KeyVariable.Length != 0)
            .Select(r => Environment.GetEnvironmentVariable(r.KeyVariable)).OfType<string>();

    private static void CheckSecrets(MixturePreset preset, IEnumerable<string> known)
    {
        var secrets = known.Concat(CredentialValues(preset)).ToArray();
        foreach (var route in preset.Routes())
            foreach (var field in new[] { route.BaseUrl, route.Model, route.KeyVariable })
                if (SecretRedactor.Redact(field, secrets) != field)
                    throw new ArgumentException("Remove sensitive values. Enter a key variable name only.");
    }
}
