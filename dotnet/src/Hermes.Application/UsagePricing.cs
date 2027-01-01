using System.Globalization;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application;

public sealed record UsageEstimate(decimal? AmountUsd, TokenUsage Priced, TokenUsage Unpriced,
    IReadOnlyList<ModelEstimate> Models)
{
    internal bool Incomplete { get; init; }
    public bool IsPartial => AmountUsd.HasValue && (Incomplete || UsagePricing.HasTokens(Unpriced));
}

public sealed record ModelEstimate(string? Model, decimal? AmountUsd, TokenUsage Priced, TokenUsage Unpriced)
{
    internal bool Incomplete { get; init; }
    public bool IsPartial => AmountUsd.HasValue && (Incomplete || UsagePricing.HasTokens(Unpriced));
}

/// <summary>Optional local USD estimates for tokens already selected by the profile's usage report.</summary>
public static class UsagePricing
{
    private const int MaxBytes = 256 * 1024;
    private const string InvalidFile = "Use an ordinary UTF-8 pricing.json file no larger than 256 KiB.";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly record struct Rates(decimal? Input, decimal? Output, decimal? Read);

    public static string FilePath(Profile profile) => Path.Combine(profile.Home, "pricing.json");

    public static void Validate(string json) => Parse(json);

    internal static (string Rates, bool Increase) ModelRates(Profile profile, string prior, string selected)
    {
        var card = ReadCard(profile);
        if (card == null || !card.TryGetValue(selected, out var rate)) return ("No local rates for this model.", false);
        card.TryGetValue(prior, out var previous);
        bool more = prior != selected && (rate.Input > (previous.Input ?? 0) || rate.Output > (previous.Output ?? 0) ||
            rate.Read > (previous.Read ?? 0));
        return ($"Local USD per million tokens   input {Price(rate.Input)}   output {Price(rate.Output)}   cache {Price(rate.Read)}", more);

        static string Price(decimal? amount) => amount?.ToString(CultureInfo.InvariantCulture) ?? "unpriced";
    }

    /// <summary>A missing rate card disables pricing. An unknown charge is distinct from an explicit zero.</summary>
    public static UsageEstimate? Estimate(Profile profile, UsageReport report)
    {
        var card = ReadCard(profile);
        if (card == null) return null;
        decimal total = 0;
        var models = new List<ModelEstimate>(report.Models.Count);
        var remaining = report.Totals;
        var unpriced = report.Totals;
        var tiers = report.ServiceTiers.ToLookup(t => t.Model, StringComparer.Ordinal);
        int matched = 0;
        foreach (var row in report.Models)
        {
            remaining = Subtract(remaining, row.Totals);
            card.TryGetValue(row.Model ?? "", out var rate);
            // Tier rows already contribute to the ordinary model totals. Remove
            // their ineligible counters before splitting cached and regular input.
            var eligible = row.Totals;
            var unattributed = row.Totals;
            long requests = row.Requests;
            bool incomplete = false;
            foreach (var tier in tiers[row.Model ?? ""])
            {
                if (tier.Requests <= 0 || tier.Requests > requests || tier.UnknownUsageRequests < 0 ||
                    tier.UnknownUsageRequests > tier.Requests)
                    throw new InvalidDataException("Inconsistent service tier requests.");
                requests -= tier.Requests;
                incomplete |= tier.UnknownUsageRequests > 0;
                unattributed = Subtract(unattributed, tier.Totals);
                eligible = Subtract(eligible, tier.Unpriced);
                matched++;
            }
            if (requests == 0 && row.Requests > 0 && HasTokens(unattributed))
                throw new InvalidDataException("Service tier usage does not match the model counters.");
            // Direct single-request estimates can carry tier metadata on the counters.
            if (Exclude(row.Totals.Tier) || Exclude(report.Totals.Tier)) eligible = new(0, 0);
            var (input, output, cached) = eligible;
            // Cache reads are contained in input. If imported counters disagree, neither
            // input bucket is reliable, but an independent output charge remains usable.
            bool consistent = cached <= input;
            long regular = consistent && rate.Input.HasValue ? input - cached : 0;
            long reads = consistent && rate.Read.HasValue ? cached : 0;
            long generated = rate.Output.HasValue ? output : 0;
            var priced = new TokenUsage(regular + reads, generated, reads);
            decimal charge = regular * rate.Input.GetValueOrDefault() + reads * rate.Read.GetValueOrDefault()
                + generated * rate.Output.GetValueOrDefault();
            total += charge;
            unpriced = Subtract(unpriced, priced);
            models.Add(new(row.Model, HasTokens(priced) ? charge / 1_000_000m : null,
                priced, Subtract(row.Totals, priced)) { Incomplete = incomplete });
        }
        if (matched != report.ServiceTiers.Count)
            throw new InvalidDataException("Service tier usage does not match the selected models.");
        // Counts-only reports can intentionally omit all model attribution.
        var covered = Subtract(report.Totals, unpriced);
        return new(HasTokens(covered) ? total / 1_000_000m : null, covered, unpriced, models.AsReadOnly())
            { Incomplete = report.UnknownUsageRequests > 0 || models.Any(m => m.Incomplete) };
    }

    private static bool Exclude(ServiceTierUsage? tier) => tier != null &&
        (tier.UnknownUsage || !ServiceTierSummary.Ordinary(tier.Requested, tier.Reported));

    internal static bool HasTokens(TokenUsage value) =>
        value.InputTokens > 0 || value.OutputTokens > 0 || value.CachedTokens > 0;

    private static TokenUsage Subtract(TokenUsage total, TokenUsage part)
    {
        if (part.InputTokens < 0 || part.OutputTokens < 0 || part.CachedTokens < 0 ||
            part.InputTokens > total.InputTokens || part.OutputTokens > total.OutputTokens || part.CachedTokens > total.CachedTokens)
            throw new InvalidDataException("Inconsistent token usage counters.");
        return new(total.InputTokens - part.InputTokens, total.OutputTokens - part.OutputTokens, total.CachedTokens - part.CachedTokens);
    }

    /// <summary>Round only for display. Keep positive sub-cent charges visible even when the label rounds to zero.</summary>
    public static string Format(decimal? usd)
    {
        if (usd is not { } amount) return "Unpriced";
        ArgumentOutOfRangeException.ThrowIfNegative(amount);
        if (amount == 0) return "$0.00";
        int digits = amount < 0.01m ? 4 : 2;
        decimal rounded = decimal.Round(amount, digits, MidpointRounding.ToEven);
        return rounded == 0 ? "~$<0.0001" : "~$" + rounded.ToString(digits == 4 ? "F4" : "F2", CultureInfo.InvariantCulture);
    }

    private static Dictionary<string, Rates>? ReadCard(Profile profile)
    {
        try
        {
            var file = new FileInfo(FilePath(profile));
            var home = new DirectoryInfo(profile.Home);
            if (home.Parent?.LinkTarget != null || home.LinkTarget != null || file.LinkTarget != null || Directory.Exists(file.FullName))
                throw new InvalidDataException(InvalidFile);
            if (!file.Exists) return null;
            long length = file.Length;
            if (length is <= 0 or > MaxBytes || (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException(InvalidFile);
            using var stream = file.OpenRead();
            var bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) throw new InvalidDataException(InvalidFile);
            int start = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            return Parse(Utf8.GetString(bytes.AsSpan(start)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            throw new InvalidDataException(InvalidFile);
        }
    }

    private static Dictionary<string, Rates> Parse(string json)
    {
        try
        {
            if (string.IsNullOrEmpty(json) || json.Length > MaxBytes || Utf8.GetByteCount(json) > MaxBytes)
                throw new InvalidDataException(InvalidFile);
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 3, AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() != 1 ||
                !root.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Supply a single models object in pricing.json.");
            var result = new Dictionary<string, Rates>(StringComparer.Ordinal);
            foreach (var model in models.EnumerateObject())
            {
                string id = model.Name;
                if (id.Length is 0 or > 512 || id.Trim() != id || id.Any(char.IsControl) || result.Count == 1024)
                    throw new InvalidDataException("Supply up to 1,024 exact model IDs of 1–512 characters in pricing.json.");
                result.Add(id, ReadRates(model.Value));
            }
            return result;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidDataException("Check pricing.json for malformed JSON or duplicate keys.");
        }
    }

    private static Rates ReadRates(JsonElement model)
    {
        if (model.ValueKind != JsonValueKind.Object || model.GetPropertyCount() == 0)
            throw new InvalidDataException("Supply at least one rate for each model in pricing.json.");
        decimal? input = null, output = null, read = null;
        foreach (var field in model.EnumerateObject())
        {
            string raw = field.Value.GetRawText();
            int point = raw.IndexOf('.');
            if (field.Value.ValueKind != JsonValueKind.Number || raw.Contains('e', StringComparison.OrdinalIgnoreCase) ||
                (point >= 0 && raw.Length - point - 1 > 8) || !field.Value.TryGetDecimal(out var rate) || rate is < 0 or > 1_000_000)
                throw new InvalidDataException("Use plain USD rates from 0 to 1,000,000 per million tokens with up to 8 decimal places.");
            switch (field.Name)
            {
                case "input": input = rate; break;
                case "output": output = rate; break;
                case "cache_read": read = rate; break;
                default: throw new InvalidDataException("Supported pricing.json rates are input, output and cache_read.");
            }
        }
        return new(input, output, read);
    }
}
