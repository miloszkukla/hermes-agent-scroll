namespace Hermes.Routines;

public enum BlueprintSlotType { Time, Enum, Text, Weekdays }

public sealed class BlueprintSlot
{
    internal BlueprintSlot(string name, BlueprintSlotType type, string label, string? defaultValue,
        string[]? options = null, bool optional = false, string help = "", bool strict = true)
    {
        if (!Enum.IsDefined(type)) throw new ArgumentOutOfRangeException(nameof(type));
        Name = name;
        Type = type;
        Label = label;
        Default = defaultValue;
        Options = Array.AsReadOnly(options ?? []);
        Optional = optional;
        Help = help;
        Strict = strict;
    }

    public string Name { get; }
    public BlueprintSlotType Type { get; }
    public string Label { get; }
    public string? Default { get; }
    public IReadOnlyList<string> Options { get; }
    public bool Optional { get; }
    public string Help { get; }
    public bool Strict { get; }
}

public sealed class AutomationBlueprint
{
    internal AutomationBlueprint(string key, string title, string category, string description, string scheduleTemplate,
        string scheduleHuman, string promptTemplate, BlueprintSlot[] slots, string[] skills, string[] tags)
    {
        Key = key;
        Title = title;
        Category = category;
        Description = description;
        ScheduleTemplate = scheduleTemplate;
        ScheduleHuman = scheduleHuman;
        PromptTemplate = promptTemplate;
        Slots = Array.AsReadOnly(slots);
        Skills = Array.AsReadOnly(skills);
        Tags = Array.AsReadOnly(tags);
    }

    public string Key { get; }
    public string Title { get; }
    public string Description { get; }
    public string Category { get; }
    public string ScheduleTemplate { get; }
    public string ScheduleHuman { get; }
    public string PromptTemplate { get; }
    public IReadOnlyList<BlueprintSlot> Slots { get; }
    public string DeliverDefault => "origin";
    public IReadOnlyList<string> Skills { get; }
    public IReadOnlyList<string> Tags { get; }
    public string Source => "builtin";
    public string? Plugin => null;
}

/// <summary>Rendered input for review. Delivery, tools, schedule and provider still require host authorization.</summary>
public sealed class BlueprintSpec
{
    internal BlueprintSpec(AutomationBlueprint template, string schedule, string prompt, IReadOnlyDictionary<string, string> values)
    {
        Key = template.Key;
        Name = template.Title;
        Schedule = schedule;
        Prompt = prompt;
        Values = values;
        Deliver = values.GetValueOrDefault("deliver") ?? template.DeliverDefault;
        Skills = template.Skills;
    }

    public string Key { get; }
    public string Name { get; }
    public string Prompt { get; }
    public string Schedule { get; }
    public string Deliver { get; }
    public IReadOnlyList<string> Skills { get; }
    public IReadOnlyDictionary<string, string> Values { get; }

    // croniter accepts a step equal to the full field width. Cronos requires the equivalent fixed zero.
    public string RoutineSchedule => Schedule switch
    {
        "*/60 * * * *" => "0 * * * *",
        "0 */24 * * *" => "0 0 * * *",
        _ => Schedule
    };
}

public sealed class BlueprintFillException : ArgumentException
{
    internal BlueprintFillException(string message, string? slot = null) : base(message) => Slot = slot;

    public string? Slot { get; }
}
