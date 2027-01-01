using System.Text;
using Hermes.Application;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private string[] MixtureSecrets(MixturePreset? preset)
    {
        var known = TerminalSecrets();
        if (preset == null) return known;
        var selected = preset.Routes().Where(r => r.KeyVariable.Length != 0)
            .Select(r => Environment.GetEnvironmentVariable(r.KeyVariable)).OfType<string>();
        return known.Concat(selected).Where(value => value.Length > 0).Distinct().ToArray();
    }

    private static IReadOnlyList<MixtureRouteUsage> VisibleMixtureRoutes(IReadOnlyList<MixtureRouteUsage> routes, string[] secrets,
        UsageLabels labels)
    {
        if (routes.Count == 0) return [];
        return routes.Select(route => route with
        {
            Origin = SafeOrigin(route.Origin, secrets),
            RouteId = SafeRouteId(route.RouteId, secrets),
            Model = labels.Model(route.Model)
        }).ToArray();
    }

    private void AddMixtureReceipts(StringBuilder text, string sessionId, MixturePreset? preset)
    {
        var receipts = _host.Store.Mixtures(sessionId, 5);
        if (receipts.Count == 0) return;
        var secrets = MixtureSecrets(preset);
        text.Append("\n\nRecent mixture requests in this chat");
        foreach (var run in receipts)
        {
            text.Append($"\n{run.StartedAt:u}   {run.Status}");
            if (run.Requests.Count == 0) text.Append("   No provider requests recorded.");
            foreach (var call in run.Requests)
            {
                string role = call.Aggregator ? "Aggregator" : $"Advisor {call.Index + 1}";
                string usage = call.Usage == null ? "unknown usage" :
                    $"{call.Usage.InputTokens:N0} in   {call.Usage.OutputTokens:N0} out   {call.Usage.CachedTokens:N0} cached";
                string route = MixtureLabel(SafeOrigin(call.Origin, secrets), SafeRouteId(call.RouteId, secrets),
                    TerminalText.Visible(call.Model, secrets, 256));
                text.Append($"\n  {role}   {route}   {call.Status}   {usage}");
            }
        }
        text.Append("\nBackups omit provider origins and route IDs.");
    }

    private static string SafeRouteId(string id, string[] secrets) =>
        id.Length == 64 && id.All(char.IsAsciiHexDigit) && !secrets.Any(id.Contains) ? id : "";

    private static string SafeOrigin(string origin, string[] secrets)
    {
        if (origin.Length > 2048 || !Uri.TryCreate(origin, UriKind.Absolute, out var url) ||
            url.Scheme is not ("https" or "http") || url.UserInfo.Length != 0 ||
            url.GetLeftPart(UriPartial.Authority) != origin)
            return "";
        return TerminalText.Visible(origin, secrets, 2048);
    }

    private static string MixtureLabel(string origin, string id, string model)
    {
        string route = origin.Length == 0 ? "(origin withheld)" : origin;
        if (id.Length > 0) route += " [" + id[..12] + "]";
        return $"{model}   {route}";
    }
}
