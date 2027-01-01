using System.Globalization;
using Hermes.Routines;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    private sealed record Starter(string Key, string Title, string Description, string Schedule, string Prompt, string? Blocker)
    {
        public RoutineDraft Draft => new(Title, Prompt, Schedule, CatchUp: false);
    }

    // Based on cron/suggestion_catalog.py in Hermes Agent 3adeaf6889d7de273a430f43b72c1df0ed474d2e (MIT).
    // Only the daily greeting has a defined fallback when no connected sources are available.
    private static readonly Starter[] Starters =
    [
        new("catalog:daily-briefing", "Daily briefing",
            "At 8am, receive a local greeting with the date. Calendar, mail and weather data are unavailable here.",
            "0 8 * * *",
            "There are no connected data sources for this routine. Use only the fallback below.\n\n" +
            "Produce a concise morning briefing for the user: today's calendar events, the local weather, and " +
            "any urgent items (unread important email, due tasks). Keep it short and scannable. If you have no " +
            "connected data sources, give a brief general good-morning with the date and offer to connect " +
            "calendar/email.",
            null),
        new("catalog:important-mail-monitor", "Important-mail monitor",
            "Check your inbox periodically and ping you ONLY about mail that actually needs attention — never " +
            "the newsletters.",
            "every 30m",
            "Check the user's inbox for new messages since the last run. For each candidate, judge urgency " +
            "against this rule: surface only mail that needs a reply today, is from a manager/family member, or " +
            "mentions a deadline. Pipe candidates through the urgency classifier (run `python3 -m " +
            "cron.scripts.classify_items --threshold 7 --criteria ...` from the hermes-agent install — resolve " +
            "the script path at run time, do not assume a fixed location) and deliver ONLY what it returns. If " +
            "nothing clears the bar, respond with [SILENT] so the user is not pinged. Requires a connected mail " +
            "source; if none is configured, explain how to connect one and then stop.",
            "Requires a connected mailbox and the urgency classifier."),
        new("catalog:weekly-review", "Weekly review",
            "Every Sunday evening, a recap of the week: what got done, what's still open, and what's coming up " +
            "next week.",
            "0 18 * * 0",
            "Produce a weekly review for the user: summarize what was accomplished this week, list still-open " +
            "items, and preview next week's calendar. Pull from whatever sources are connected (calendar, task " +
            "tools, recent conversations). Keep it tight.",
            "Requires connected tasks, private weekly history and calendar data."),
        new("catalog:standup-reminder", "Workday start reminder",
            "A weekday nudge at 9am with your day's agenda and top priorities, so you start focused.",
            "0 9 * * 1-5",
            "Give the user a brief weekday start-of-day nudge: their calendar for today and the 1-3 " +
            "highest-priority things to focus on, inferred from recent context and any task tools. Encouraging, " +
            "short, one message.",
            "Requires connected daily tasks and calendar data.")
    ];

    public string StarterSuggestionReview() =>
        $"Add starter suggestions to {Profile.Name}?\n\n" +
        string.Join("\n\n", Starters.Select(s =>
            $"{s.Title}   {s.Schedule}\n{s.Description}\n" +
            (s.Blocker ?? "Uses the catalog’s local fallback."))) +
        "\n\nUp to five pending suggestions. Previously decided entries and duplicates are skipped. " +
        "This saves proposals only. No job, model request, script or message will start.";

    public IReadOnlyList<RoutineSuggestion> AddStarterSuggestions()
    {
        List<RoutineSuggestion> added = [];
        foreach (var item in Starters)
        {
            var pending = Routines.Suggest(item.Title, item.Description, "catalog", item.Key, item.Draft);
            if (pending != null) added.Add(pending);
        }
        return added.AsReadOnly();
    }

    public string? BlueprintBlocker(string key) => key switch
    {
        "morning-brief" => "Requires connected mail, calendar and weather data.",
        "important-mail" => "Requires a connected mailbox and the urgency classifier.",
        "weekly-review" => "Requires connected tasks, private weekly history and calendar data.",
        "workday-start" => "Requires connected daily tasks and calendar data.",
        "evening-winddown" => "Requires connected calendar and weather data.",
        "news-digest" => "Requires live news search and a history of previously delivered links.",
        "price-watch" => "Requires live price checks and persistent product state.",
        "competitor-watch" => "Requires live company research and persistent event history.",
        "learn-daily" => "Requires access to previous lessons across routine runs.",
        "custom-reminder" or "bill-renewal-watch" or "habit-checkin" or "hydration-move" or
            "meal-plan" or "gratitude-journal" or "on-this-day" => RoutinePolicy(),
        _ => "Unknown automation blueprint."
    };

    private string? RoutinePolicy() => !Settings.Allows(Toolset.Routines) ?
        "Enable the routines toolset for this profile before scheduling." : null;

    public string? SuggestionBlocker(RoutineSuggestion suggestion)
    {
        ArgumentNullException.ThrowIfNull(suggestion);
        if (suggestion.Source == "usage") return RepeatTaskBlocker(suggestion) ?? RoutinePolicy();
        if (suggestion.Source != "catalog")
            return "This source cannot schedule a native routine. You can dismiss this suggestion.";
        var starter = Starters.FirstOrDefault(s => s.Key == suggestion.DedupKey);
        if (starter == null || starter.Draft != suggestion.Draft || starter.Title != suggestion.Title ||
            starter.Description != suggestion.Description)
            return "This suggestion no longer matches the built-in catalog. Dismiss it and review the available templates.";
        return starter.Blocker ?? RoutinePolicy();
    }

    public RoutineSuggestion ResolveSuggestion(string reference, IReadOnlyList<RoutineSuggestion>? displayed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        string value = reference.Trim();
        if (value.Length == 32 && value.All(char.IsAsciiHexDigit))
        {
            var candidate = Routines.FindSuggestion(value.ToLowerInvariant());
            if (candidate == null || !value.Equals(candidate.Id, StringComparison.OrdinalIgnoreCase))
                throw MissingSuggestion();
            return candidate;
        }
        if (!value.All(char.IsAsciiDigit))
            return Routines.FindSuggestion(value) ?? throw MissingSuggestion();
        if (displayed == null || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
            index <= 0 || index > displayed.Count)
            throw new InvalidOperationException("Run /suggestions and use a number from the displayed list.");
        var selected = displayed[index - 1];
        var current = Routines.FindSuggestion(selected.Id);
        if (current == null || selected.CreatedAt != current.CreatedAt || selected.Title != current.Title ||
            selected.Description != current.Description || selected.Draft != current.Draft ||
            selected.Source != current.Source || selected.DedupKey != current.DedupKey)
            throw MissingSuggestion();
        return selected;
    }

    private static InvalidOperationException MissingSuggestion() =>
        new("The suggestion is unavailable or has changed. Run /suggestions to review the current list.");
}
