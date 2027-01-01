using System.Globalization;
using Hermes.Runtime;

namespace Hermes.Application;

/// <summary>A separate inference route. Only the name of its key variable is stored.</summary>
public sealed record FallbackEndpoint(ProviderKind Protocol, string BaseUrl, string Model, string KeyVariable = "")
{
    internal static string Normalize(string url) => new Uri(url).AbsoluteUri.TrimEnd('/');

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Model) || Model.Length > 256 || Model.Trim() != Model || !DisplaySafe(Model) ||
            string.IsNullOrWhiteSpace(BaseUrl) || BaseUrl.Length > 2048 || BaseUrl.Trim() != BaseUrl ||
            BaseUrl.Any(char.IsWhiteSpace) || BaseUrl.Contains('\\') || !DisplaySafe(BaseUrl))
            throw new ArgumentException("Enter a fallback provider URL and model without control characters.");
        new Preferences { Protocol = Protocol, BaseUrl = BaseUrl, Model = Model, KeyVariable = KeyVariable }.Validate();

        static bool DisplaySafe(string value) =>
            !value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);
    }
}

/// <summary>Fixed positions give the saved settings value equality across profile reloads.</summary>
public sealed record FallbackPlan(FallbackEndpoint First, FallbackEndpoint? Second = null, FallbackEndpoint? Third = null)
{
    public IEnumerable<FallbackEndpoint> Routes()
    {
        yield return First;
        if (Second != null) yield return Second;
        if (Third != null) yield return Third;
    }

    internal void Validate(Preferences primary)
    {
        if (First == null || Second == null && Third != null)
            throw new ArgumentException("Choose fallback providers in order, starting with the first.");
        var routes = new HashSet<(string, string)> { (FallbackEndpoint.Normalize(primary.BaseUrl), primary.Model) };
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(primary.KeyVariable))
            variables[primary.KeyVariable] = FallbackEndpoint.Normalize(primary.BaseUrl);
        foreach (var route in Routes())
        {
            route.Validate();
            var url = FallbackEndpoint.Normalize(route.BaseUrl);
            if (!routes.Add((url, route.Model)))
                throw new ArgumentException("A provider and model may appear only once in the fallback list, including the primary.");
            if (route.KeyVariable.Length == 0) continue;
            if (variables.TryGetValue(route.KeyVariable, out var previous) && previous != url)
                throw new ArgumentException("Use separate key variables for different inference endpoints.");
            variables[route.KeyVariable] = url;
        }
    }
}
