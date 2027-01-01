using System.Text;
using Hermes.Application;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string MixtureUsage = "Use moa setup, moa status [--json] or moa clear.";

    private async Task<int> MixtureCommandAsync(CancellationToken token)
    {
        bool status = _args.Action is "" or "status";
        if (!status && _args.Action is not ("setup" or "clear") || _args.At(2) != null)
            throw new ArgumentException(MixtureUsage);
        foreach (var key in _args.Keys)
        {
            if (key is "home" or "profile" or "yes") continue;
            if (status && key is "json" or "format") continue;
            throw new ArgumentException(MixtureUsage);
        }
        token.ThrowIfCancellationRequested();
        if (status)
        {
            if (_args.Get("format") is not (null or "text" or "json")) throw new ArgumentException(MixtureUsage);
            return ShowMixture(null);
        }
        if (!LocalTerminal)
            throw new ArgumentException("Changing mixture routes requires an interactive private terminal.");
        UseEditor();

        var preset = _args.Action == "setup" ? await ChooseMixtureAsync(token) : null;
        if (_args.Action == "setup" && preset == null)
        {
            diagnostics.WriteLine("Mixture setup cancelled.");
            return 1;
        }
        var review = _host.Mixtures.Review(preset);
        if (!await ApproveTerminalSelectionAsync(review.Approval, token))
        {
            diagnostics.WriteLine("Mixture change declined.");
            return 1;
        }
        token.ThrowIfCancellationRequested();
        _host.Mixtures.Apply(review);
        output.WriteLine(preset == null ? "Cleared this profile's mixture preset." :
            "Saved mixture routes. Type /moa TEXT in a private local chat to review a request.");
        return 0;
    }

    private async Task<MixturePreset?> ChooseMixtureAsync(CancellationToken token)
    {
        diagnostics.WriteLine("Choose two or three distinct advisor models, then an aggregator. Enter each destination explicitly.");
        diagnostics.WriteLine("Enter public URLs and variable names only. Never type a key. Type /cancel to leave.");
        string? count = await Field("Number of advisors (2 or 3)");
        if (count == null) return null;
        if (count is not ("2" or "3")) throw new ArgumentException("Choose 2 or 3 advisors.");
        var routes = new List<FallbackEndpoint>();
        int advisors = count == "2" ? 2 : 3;
        for (int i = 0; i <= advisors; i++)
        {
            diagnostics.WriteLine(i == advisors ? "Aggregator" : $"Advisor {i + 1}");
            if (await Field("Transport (chat, responses or anthropic)") is not { } value) return null;
            var kind = Protocol(value);
            if (await Field("Provider base URL") is not { } url || await Field("Model ID") is not { } model ||
                await Field("Key variable name (blank for none)", optional: true) is not { } variable)
                return null;
            routes.Add(new(kind, url, model, variable));
        }
        return new(routes[0], routes[1], routes[^1], advisors == 3 ? routes[2] : null);

        async Task<string?> Field(string label, bool optional = false)
        {
            DiscardTerminalInput(token);
            diagnostics.Write(label + " › ");
            diagnostics.Flush();
            string? answer = await ReadLineAsync(token);
            if (answer == null || answer.Trim().Equals("/cancel", StringComparison.OrdinalIgnoreCase)) return null;
            if (answer.Length > 2048 || answer.Any(char.IsControl) || !optional && string.IsNullOrWhiteSpace(answer))
                throw new ArgumentException("Supply each requested setting as a single line.");
            return answer.Trim();
        }
    }

    private int ShowMixture(Conversation? chat)
    {
        var preset = _host.Mixtures.Read();
        var report = new StringBuilder($"Mixture of Agents   •   {_host.Profile.Name}");
        if (preset == null) report.Append("\nNo mixture preset. Run hermes-dotnet moa setup.");
        else
        {
            int index = 0;
            foreach (var route in preset.Advisors()) Row($"Advisor {++index}", route);
            Row("Aggregator", preset.Aggregator);
            report.Append("\nEach question requires separate advisor and aggregator approvals.");
        }
        if (chat?.Session != null) AddMixtureReceipts(report, chat.Session.Id, preset);
        if (chat?.Mixture != null) report.Append('\n').Append(MixtureDraftHint);
        return Print(new { configured = preset != null, preset }, report.ToString());

        void Row(string role, FallbackEndpoint route)
        {
            string key = route.KeyVariable.Length == 0 ? "(none)" : route.KeyVariable;
            report.Append($"\n{role}   {route.Protocol}   {route.BaseUrl}\n  Model   {route.Model}\n  Key variable   {key}");
        }
    }
}
