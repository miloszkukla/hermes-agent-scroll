namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string BillingRefusal =
        "Type /billing at the idle prompt of a private local chat. Nothing was sent or changed.";

    internal static void GuardBillingControl(string text)
    {
        if (ControlReason(text, null) == BillingRefusal) throw new ArgumentException(BillingRefusal);
    }

    private async Task BillingCommandAsync(string line, string argument, CancellationToken token)
    {
        if (!PrivateWriteTerminal || ReferenceEquals(input, Console.In) && _editor == null ||
            line.Any(char.IsControl) || _editor?.Recalled == true || _args.Json || _args.StreamJson)
            throw new InvalidOperationException(BillingRefusal);
        bool plan = string.Equals(argument, "plan", StringComparison.OrdinalIgnoreCase);
        if (!plan && argument.Length != 0)
            throw new ArgumentException("Use /billing or /billing plan. Payments, top-ups and plan changes are unavailable here.");
        if (!_args.Has("portal") || !_host.Portal.IsSignedIn)
            throw new InvalidOperationException("Billing requires an existing Nous sign-in. Start a private chat with --portal and --model ID.");

        string details = plan
            ? (await _host.Portal.GetBillingPlanAsync(token)).Details
            : (await _host.Portal.GetBillingOverviewAsync(token)).Details;
        token.ThrowIfCancellationRequested();
        output.WriteLine(details);
    }
}
