using System.Globalization;
using System.Text.Json;
using static Hermes.Portal.BillingFields;

namespace Hermes.Portal;

/// <summary>Only allowlisted values from the account overview, available during this sign-in.</summary>
public sealed class PortalBillingOverview
{
    private readonly Func<bool> _current;
    public bool IsCurrent => _current();
    public decimal? BalanceUsd { get => IsCurrent ? field : null; }
    public decimal? MonthlyLimitUsd { get => IsCurrent ? field : null; }
    public decimal? SpentThisMonthUsd { get => IsCurrent ? field : null; }
    public bool? DefaultCeiling { get => IsCurrent ? field : null; }
    public bool? AutoReload { get => IsCurrent ? field : null; }
    public decimal? ReloadThresholdUsd { get => IsCurrent ? field : null; }
    public decimal? ReloadToUsd { get => IsCurrent ? field : null; }
    public bool? KeepGoingOnCredits { get => IsCurrent ? field : null; }

    internal PortalBillingOverview(JsonElement body, Func<bool> current)
    {
        _current = current;
        var cap = Field(body, "monthlyCap");
        var reload = Field(body, "autoReload");
        BalanceUsd = Amount(body, "balanceUsd", allowNegative: true);
        MonthlyLimitUsd = Amount(cap, "limitUsd");
        SpentThisMonthUsd = Amount(cap, "spentThisMonthUsd");
        DefaultCeiling = Flag(cap, "isDefaultCeiling");
        AutoReload = Flag(reload, "enabled");
        ReloadThresholdUsd = Amount(reload, "thresholdUsd");
        ReloadToUsd = Amount(reload, "reloadToUsd");
        KeepGoingOnCredits = Flag(Field(body, "keepGoingOnCredits"), "enabled");
    }

    public string Details => Format("Nous Portal billing (read-only)", Rows);

    public IReadOnlyList<(string Label, string Value)> Rows
    {
        get
        {
            if (!IsCurrent) return [];
            string cap = Usd(MonthlyLimitUsd) + (DefaultCeiling == true ? " (default ceiling)" : "");
            string reload = Switch(AutoReload);
            if (AutoReload == true) reload += $", threshold {Usd(ReloadThresholdUsd)}, target {Usd(ReloadToUsd)}";
            IReadOnlyList<(string, string)> rows =
            [
                ("Balance", Usd(BalanceUsd)),
                ("Monthly spending limit", cap),
                ("Spent this month", Usd(SpentThisMonthUsd)),
                ("Auto-reload", reload),
                ("Keep going on credits", Switch(KeepGoingOnCredits))
            ];
            return IsCurrent ? rows : [];
        }
    }

    private static string Usd(decimal? amount) => amount is decimal value ? "$" + Number(value) : Unknown;
    private static string Switch(bool? value) => value switch { true => "on", false => "off", _ => Unknown };
    public override string ToString() => "Nous Portal billing overview";
}

internal static class BillingFields
{
    internal const string Unknown = "unavailable";
    internal const string Closed = "The Nous sign-in changed. Check billing again.";

    internal static string Format(string heading, IReadOnlyList<(string Label, string Value)> rows) =>
        rows.Count == 0 ? Closed : heading + "\n" + string.Join('\n', rows.Select(row => $"{row.Label} • {row.Value}"));

    internal static JsonElement Field(JsonElement body, string key) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var item) ? item : default;

    internal static bool? Flag(JsonElement body, string key) => Field(body, key).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };

    internal static decimal? Amount(JsonElement body, string key, bool allowNegative = false)
    {
        var raw = Field(body, key);
        string? text = raw.ValueKind switch
        {
            JsonValueKind.String => raw.GetString()?.Trim(),
            JsonValueKind.Number => raw.GetRawText(),
            _ => null
        };
        // Restrict decimal precision so parsing cannot round a tiny nonzero amount to zero.
        if (text is not { Length: > 0 and <= 32 } || text.Count(char.IsAsciiDigit) > 28 ||
            text.Any(c => !char.IsAsciiDigit(c) && c is not ('.' or '+' or '-'))) return null;
        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        return decimal.TryParse(text, style, CultureInfo.InvariantCulture, out var amount) &&
            (allowNegative || amount >= 0) ? amount : null;
    }

    internal static string Number(decimal value) =>
        value.ToString(decimal.IsInteger(value) ? "0" : "0.00##########################", CultureInfo.InvariantCulture);
}
