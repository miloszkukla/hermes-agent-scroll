using System.Globalization;
using System.Text.Json;
using static Hermes.Portal.BillingFields;

namespace Hermes.Portal;

/// <summary>Read-only projection of the current plan. Never includes tier IDs or the purchase catalog.</summary>
public sealed class PortalBillingPlan
{
    private readonly Func<bool> _current;
    private readonly IReadOnlyList<(string Label, string Value)> _rows;
    public bool IsCurrent => _current();
    public IReadOnlyList<(string Label, string Value)> Rows => IsCurrent ? _rows : [];
    public string Details => Format("Nous Portal plan (read-only)", Rows);

    internal PortalBillingPlan(JsonElement body, Func<bool> current)
    {
        _current = current;
        var plan = Field(body, "current");
        if (plan.ValueKind == JsonValueKind.Null)
        {
            _rows = [("Current plan", "No current subscription")];
            return;
        }
        if (Text(plan, "tierId") == null && Text(plan, "id") == null)
        {
            _rows = [("Current plan", Unknown)];
            return;
        }
        var name = PlanName(Text(plan, "tierName") ?? Text(plan, "name"));
        var cancel = Flag(plan, "cancelAtPeriodEnd");
        string cancellation = cancel switch { true => "yes", false => "no", _ => Unknown };
        List<(string, string)> rows =
        [
            ("Current plan", name),
            ("Monthly credits", Credits(plan, "monthlyCredits")),
            ("Credits remaining", Credits(plan, "creditsRemaining")),
            ("Cycle ends", Date(plan, "cycleEndsAt")),
            ("Cancellation at period end", cancellation)
        ];
        if (cancel == true)
            rows.Add(("Cancellation effective", Date(plan, "cancellationEffectiveAt")));
        else if (Text(plan, "pendingDowngradeTierName") is { } next)
        {
            rows.Add(("Scheduled downgrade", PlanName(next)));
            rows.Add(("Downgrade date", Date(plan, "pendingDowngradeAt")));
        }
        _rows = rows.AsReadOnly();
    }

    private static string? Text(JsonElement plan, string key) =>
        Field(plan, key) is { ValueKind: JsonValueKind.String } raw &&
        raw.GetString() is { Length: > 0 and <= 256 } text && !string.IsNullOrWhiteSpace(text) ? text : null;

    // Pinned upstream tier names only. A deployment can return arbitrary labels or IDs here.
    private static string PlanName(string? name) => name?.ToLowerInvariant() switch
    {
        "free" => "Free", "plus" => "Plus", "super" => "Super", "ultra" => "Ultra",
        _ => Unknown
    };

    private static string Credits(JsonElement plan, string key) =>
        Amount(plan, key) is decimal amount ? Number(amount) : Unknown;

    private static string Date(JsonElement plan, string key)
    {
        if (Text(plan, key) is not { } text) return Unknown;
        var culture = CultureInfo.InvariantCulture;
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", culture, DateTimeStyles.None, out var day))
            return day.ToString("yyyy-MM-dd", culture);
        if ((text.EndsWith('Z') || text.Length > 6 && text[^6] is '+' or '-') &&
            Field(plan, key).TryGetDateTimeOffset(out var value))
            return value.ToString("yyyy-MM-dd HH:mm zzz", culture);
        return Unknown;
    }

    public override string ToString() => "Nous Portal plan overview";
}
