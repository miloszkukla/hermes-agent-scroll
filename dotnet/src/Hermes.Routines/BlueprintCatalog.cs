using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Hermes.Routines;

/// <summary>Pure built-in automation templates. Reading and rendering never opens a profile or creates a job.</summary>
public static partial class BlueprintCatalog
{
    public const int MaxFieldLength = 2048;

    public static IReadOnlyDictionary<string, string> WeekdayPresets { get; } =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["everyday"] = "*", ["weekdays"] = "1-5", ["weekends"] = "0,6"
        });

    public static IReadOnlyList<AutomationBlueprint> All { get; } = Array.AsReadOnly(BuiltIns());

    public static AutomationBlueprint? Find(string key) => All.FirstOrDefault(b => b.Key == key);

    private static AutomationBlueprint Require(string key) =>
        Find(key) ?? throw new BlueprintFillException("Unknown automation blueprint.");

    public static BlueprintSpec? Prefill(string key)
    {
        try { return Fill(key); }
        catch (BlueprintFillException) { return null; }
    }

    public static BlueprintSpec Fill(string key, IReadOnlyDictionary<string, string>? values = null)
    {
        var template = Require(key);
        var resolved = Resolve(template, values);
        var schedule = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var slot in template.Slots)
        {
            if (!resolved.TryGetValue(slot.Name, out var value)) continue;
            switch (slot.Type)
            {
                case BlueprintSlotType.Time:
                    var time = ClockTime().Match(value.Trim());
                    if (!time.Success)
                        throw new BlueprintFillException("Invalid time. Use 24-hour time such as 08:00.", slot.Name);
                    schedule["hour"] = Unpad(time.Groups[1].Value);
                    schedule["minute"] = Unpad(time.Groups[2].Value);
                    break;
                case BlueprintSlotType.Weekdays:
                    if (!WeekdayPresets.TryGetValue(value, out var dow))
                        throw new BlueprintFillException("Choose everyday, weekdays or weekends for recurrence.", slot.Name);
                    schedule["dow"] = dow;
                    break;
                case BlueprintSlotType.Enum when slot.Strict:
                    if (!slot.Options.Contains(value, StringComparer.Ordinal))
                        throw new BlueprintFillException($"Choose one of {string.Join(", ", slot.Options)} for {slot.Name}.", slot.Name);
                    if (slot.Name == "day")
                        schedule["dow"] = ((int)Enum.Parse<DayOfWeek>(value, true)).ToString(CultureInfo.InvariantCulture);
                    else schedule[slot.Name] = value;
                    break;
            }
        }

        return new(template, Substitute(template.ScheduleTemplate, schedule), Substitute(template.PromptTemplate, resolved),
            new ReadOnlyDictionary<string, string>(resolved));
    }

    // Values are never evaluated as regex replacement syntax or scanned again for placeholders.
    private static string Substitute(string template, Dictionary<string, string> values) =>
        Placeholder().Replace(template, match => values.TryGetValue(match.Groups[1].Value, out var value)
            ? value : throw new BlueprintFillException("A blueprint placeholder has no matching value.", match.Groups[1].Value));

    [GeneratedRegex(@"\{([a-z][a-z0-9_]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    // TimeOnly.TryParseExact also accepts 24:00 as the next day.
    [GeneratedRegex(@"\A([01]?[0-9]|2[0-3]):([0-5][0-9])\z", RegexOptions.CultureInvariant)]
    private static partial Regex ClockTime();

    private static string Unpad(string number) => number.Length == 2 && number[0] == '0' ? number[1..] : number;

    private static Dictionary<string, string> Resolve(AutomationBlueprint template, IReadOnlyDictionary<string, string>? supplied)
    {
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (supplied != null)
        {
            foreach (var (key, value) in supplied)
            {
                if (!template.Slots.Any(s => s.Name == key) || !inputs.TryAdd(key, value))
                {
                    string? name = key is { Length: > 0 and <= 48 } && key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
                        ? key : null;
                    string valid = string.Join(", ", template.Slots.Select(s => s.Name));
                    throw new BlueprintFillException($"Unknown or repeated slot. Available fields are {valid}.", name);
                }
            }
        }
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var slot in template.Slots)
        {
            var value = inputs.TryGetValue(slot.Name, out var raw) ? raw : slot.Default;
            if (string.IsNullOrWhiteSpace(value))
            {
                if (slot.Optional) continue;
                throw new BlueprintFillException($"Provide a value for {slot.Name} ({slot.Label}).", slot.Name);
            }
            if (value.Length > MaxFieldLength || value.EnumerateRunes().Any(rune => rune == Rune.ReplacementChar ||
                Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                    UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
                throw new BlueprintFillException($"Use one line of up to 2,048 characters for {slot.Name}.", slot.Name);
            result.Add(slot.Name, value);
        }
        return result;
    }
}
