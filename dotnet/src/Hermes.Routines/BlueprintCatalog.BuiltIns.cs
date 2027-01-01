// Derived from cron/blueprint_catalog.py in Hermes Agent (3adeaf6889d7de273a430f43b72c1df0ed474d2e).
// Copyright (c) 2025 Nous Research. Distributed under the MIT license in LICENSE.
namespace Hermes.Routines;

public static partial class BlueprintCatalog
{
    private static AutomationBlueprint[] BuiltIns()
    {
        static BlueprintSlot Time(string value) =>
            new("time", BlueprintSlotType.Time, "What time?", value, help: "24h local time, e.g. 08:00");
        static BlueprintSlot Day(string value) =>
            new("day", BlueprintSlotType.Enum, "Which day?", value, ["sunday", "monday", "friday", "saturday"]);
        static BlueprintSlot Repeat(string value) =>
            new("recurrence", BlueprintSlotType.Weekdays, "Repeat on", value, [.. WeekdayPresets.Keys]);
        var deliver = new BlueprintSlot("deliver", BlueprintSlotType.Enum, "Where to deliver?", "origin",
            ["origin", "local", "telegram", "discord", "email"], strict: false,
            help: "origin = the chat you set this up from (or your configured home channel when created from " +
                "the dashboard); local = save only, no message; or any connected platform name");

        return
        [
            new("morning-brief", "Morning briefing", "daily",
                description: "A short daily briefing: today's calendar, weather, and anything urgent waiting on you.",
                scheduleTemplate: "{minute} {hour} * * *", scheduleHuman: "daily at 08:00",
                promptTemplate:
                    "Produce a concise morning briefing for the user: today's calendar events, the local " +
                    "weather, and any urgent items. Read calendar and mail from whatever the user has " +
                    "connected (connected apps such as Gmail, Google Calendar or Outlook, or a set-up " +
                    "mail/calendar skill). Use today's exact local day window; flag overlapping or " +
                    "back-to-back meetings; note prep for meetings that a recent email relates to; list mail " +
                    "that needs a reply or has a deadline today. Suggest actions in the brief, but do not send " +
                    "mail, edit events, or create tasks. Keep it short and scannable. If no calendar or mail " +
                    "source is connected, give a brief good-morning with the date and weather and offer to " +
                    "connect calendar/email.",
                slots: [Time("08:00"), deliver],
                skills: [], tags: ["daily", "briefing"]),

            new("important-mail", "Important-mail monitor", "email",
                description:
                    "Check your inbox periodically and ping you ONLY about mail that actually needs attention.",
                scheduleTemplate: "*/{interval_min} * * * *", scheduleHuman: "every 30 minutes",
                promptTemplate:
                    "Check the user's inbox for new messages since the last run. Surface ONLY mail matching: " +
                    "{criteria}. Score candidates with the urgency classifier and deliver only what clears the " +
                    "bar; if nothing does, respond with [SILENT]. Requires a connected mail source; if none is " +
                    "configured, explain how to connect one and stop.",
                slots:
                [
                    new("interval_min", BlueprintSlotType.Enum, "How often?", "30", ["15", "30", "60"],
                        help: "minutes between checks"),
                    new("criteria", BlueprintSlotType.Text, "Only notify me if the mail…",
                        "needs a reply today, is from my manager or family, or mentions a deadline"),
                    deliver
                ],
                skills: ["email-inbox-triage"], tags: ["email", "monitor"]),

            new("weekly-review", "Weekly review", "weekly",
                description: "A weekly recap: what got done, what's still open, and what's coming up.",
                scheduleTemplate: "{minute} {hour} * * {dow}", scheduleHuman: "sunday at 18:00",
                promptTemplate:
                    "Run the weekly-review-planning skill's procedure for the user: review the completed week " +
                    "and coming 1-2 weeks across connected calendar, tasks, notes, and email; surface " +
                    "commitments, stalled projects, and waiting items; build a capacity-aware plan for next " +
                    "week. Recommendations and drafts only — no mutations without approval. Keep the output in " +
                    "the skill's seven-section shape.",
                slots: [Time("18:00"), Day("sunday"), deliver],
                skills: ["weekly-review-planning"], tags: ["weekly", "review"]),

            new("workday-start", "Workday start reminder", "daily",
                description: "A weekday nudge with your agenda and top priorities.",
                scheduleTemplate: "{minute} {hour} * * 1-5", scheduleHuman: "weekdays at 09:00",
                promptTemplate:
                    "Give the user a brief weekday start-of-day nudge: today's calendar and the 1-3 " +
                    "highest-priority things to focus on, inferred from recent context and any task tools. " +
                    "Encouraging, short, one message.",
                slots: [Time("09:00"), deliver],
                skills: [], tags: ["daily", "focus"]),

            new("custom-reminder", "Custom reminder", "general",
                description: "A recurring reminder in your own words, on your schedule.",
                scheduleTemplate: "{minute} {hour} * * {dow}", scheduleHuman: "everyday at 14:00",
                promptTemplate: "Remind the user: {what}",
                slots:
                [
                    new("what", BlueprintSlotType.Text, "Remind me to…", "take a break and stretch"),
                    Time("14:00"),
                    Repeat("everyday"),
                    deliver
                ],
                skills: [], tags: ["reminder"]),

            new("evening-winddown", "Evening wind-down", "daily",
                description:
                    "An end-of-day check-in: tomorrow's calendar at a glance and anything you should prep " +
                    "tonight.",
                scheduleTemplate: "{minute} {hour} * * *", scheduleHuman: "daily at 21:00",
                promptTemplate:
                    "Give the user a short evening wind-down: tomorrow's calendar, any early commitments to " +
                    "prep for, and one gentle nudge to wrap up loose ends from today. Keep it calm and brief — " +
                    "one message. If no calendar is connected, just offer a friendly sign-off and the weather " +
                    "for tomorrow.",
                slots: [Time("21:00"), deliver],
                skills: [], tags: ["daily", "evening"]),

            new("news-digest", "Topic news digest", "general",
                description:
                    "A recurring digest on a topic you care about — deduped against what was already sent, so " +
                    "only genuinely new items land.",
                scheduleTemplate: "{minute} {hour} * * {dow}", scheduleHuman: "weekdays at 18:00",
                promptTemplate:
                    "Search the web for new and noteworthy items about: {topic}. Dedupe against what you sent " +
                    "in previous runs — only include genuinely new developments. Deliver a tight digest of at " +
                    "most {count} bullets, each one line with a link. If nothing new since last run, respond " +
                    "with [SILENT].",
                slots:
                [
                    new("topic", BlueprintSlotType.Text, "What topic?", "AI and technology",
                        help: "a subject, product, person, or search phrase"),
                    Time("18:00"),
                    Repeat("weekdays"),
                    new("count", BlueprintSlotType.Enum, "How many bullets?", "5", ["3", "5", "8"]),
                    deliver
                ],
                skills: [], tags: ["digest", "research"]),

            new("bill-renewal-watch", "Bills & renewals reminder", "general",
                description:
                    "A heads-up before a recurring payment, subscription renewal, or due date — so nothing " +
                    "auto-charges by surprise.",
                scheduleTemplate: "{minute} {hour} * * {dow}", scheduleHuman: "everyday at 10:00",
                promptTemplate:
                    "Remind the user about an upcoming payment or renewal: {what}. Phrase it as an actionable " +
                    "heads-up (e.g. 'review or cancel before it renews'), not just a notification. One short " +
                    "message.",
                slots:
                [
                    new("what", BlueprintSlotType.Text, "What's due?", "my streaming subscription renews soon"),
                    Time("10:00"),
                    Repeat("everyday"),
                    deliver
                ],
                skills: [], tags: ["reminder", "finance"]),

            new("price-watch", "Price & availability watch", "general",
                description:
                    "Watch an exact product, flight, hotel, or listing and alert when your price or " +
                    "availability condition is met.",
                scheduleTemplate: "0 */{interval_h} * * *", scheduleHuman: "on a schedule",
                promptTemplate:
                    "Load the product-price-monitor skill and run the tick for this watch: {item}. Alert " +
                    "condition: {condition}. Compare the normalized all-in price/availability against stored " +
                    "state, suppress duplicate alerts, and never overwrite last-known-good state with a failed " +
                    "fetch. If no condition is met, respond with [SILENT]. On the first run, execute the " +
                    "skill's setup phase first: pin the exact item, verify one live fetch, and write the watch " +
                    "contract state file.",
                slots:
                [
                    new("item", BlueprintSlotType.Text, "What exactly to watch?",
                        "a product URL or exact flight/hotel/listing description",
                        help: "URL or precise description — variant, dates, seller"),
                    new("condition", BlueprintSlotType.Text, "Alert me when…",
                        "the all-in price drops below my target",
                        help: "threshold price (state the currency), availability, or terms change"),
                    new("interval_h", BlueprintSlotType.Enum, "How often?", "6", ["1", "3", "6", "12", "24"],
                        help: "hours between checks — be gentle with rate limits"),
                    deliver
                ],
                skills: ["product-price-monitor"], tags: ["prices", "shopping", "travel", "monitor"]),

            new("competitor-watch", "Competitor news watch", "general",
                description:
                    "Track named companies for material news — launches, pricing, funding, filings — with a " +
                    "cited digest.",
                scheduleTemplate: "{minute} {hour} * * {dow}", scheduleHuman: "monday at 09:00",
                promptTemplate:
                    "Load the competitor-news-monitor skill and run the tick for this watch: companies " +
                    "{companies}; event categories {categories}. Collect incrementally from the last cutoff, " +
                    "deduplicate by underlying event, score materiality against the watch contract, and " +
                    "deliver a cited digest of material events only. If there are no material events, respond " +
                    "with [SILENT]. On the first run, execute the skill's setup phase first: freeze the " +
                    "watchlist, build source coverage, and write the watch contract state file.",
                slots:
                [
                    new("companies", BlueprintSlotType.Text, "Which companies?",
                        "two or three competitors, by canonical name",
                        help: "canonical names and domains; aliases help dedup"),
                    new("categories", BlueprintSlotType.Text, "Which events matter?",
                        "product launches, pricing changes, funding, partnerships, executive moves, incidents"),
                    Time("09:00"),
                    Repeat("monday"),
                    deliver
                ],
                skills: ["competitor-news-monitor"], tags: ["competitors", "news", "monitor", "research"]),

            new("habit-checkin", "Habit check-in", "general",
                description: "A recurring nudge to keep a habit on track and reflect on whether you did it.",
                scheduleTemplate: "{minute} {hour} * * {dow}", scheduleHuman: "everyday at 20:00",
                promptTemplate:
                    "Nudge the user about their habit: {habit}. Ask whether they did it today, keep it warm " +
                    "and non-judgmental, and offer a one-line word of encouragement. One short message.",
                slots:
                [
                    new("habit", BlueprintSlotType.Text, "Which habit?", "20 minutes of reading"),
                    Time("20:00"),
                    Repeat("everyday"),
                    deliver
                ],
                skills: [], tags: ["habit", "wellbeing"]),

            new("hydration-move", "Hydration & movement nudge", "general",
                description: "A periodic nudge during the day to drink water, stand up, and stretch.",
                scheduleTemplate: "0 {start_hour}-{end_hour}/{interval_hours} * * 1-5", scheduleHuman: "weekdays, every hour",
                promptTemplate:
                    "Send the user a brief, friendly nudge to drink some water, stand up, and stretch for a " +
                    "moment. Vary the wording each time so it doesn't feel robotic. One short line.",
                slots:
                [
                    new("interval_hours", BlueprintSlotType.Enum, "How often?", "1", ["1", "2", "3"],
                        help: "hours between nudges"),
                    new("start_hour", BlueprintSlotType.Enum, "Start hour", "9", ["7", "8", "9", "10"],
                        help: "first hour of the active window (24h)"),
                    new("end_hour", BlueprintSlotType.Enum, "End hour", "17", ["16", "17", "18", "19"],
                        help: "last hour of the active window (24h)"),
                    deliver
                ],
                skills: [], tags: ["wellbeing", "focus"]),

            new("meal-plan", "Weekly meal plan", "weekly",
                description:
                    "A weekly meal plan plus a consolidated grocery list, tuned to your diet and how much time " +
                    "you have to cook.",
                scheduleTemplate: "{minute} {hour} * * {dow}", scheduleHuman: "sunday at 17:00",
                promptTemplate:
                    "Build the user a meal plan for the coming week: {meals} per day, suited to a {diet} diet " +
                    "and roughly {effort} cooking effort. Include a consolidated grocery list grouped by " +
                    "aisle. Keep blueprints simple and skimmable.",
                slots:
                [
                    new("diet", BlueprintSlotType.Enum, "Diet?", "no restrictions",
                        ["no restrictions", "vegetarian", "vegan", "high-protein", "low-carb"]),
                    new("meals", BlueprintSlotType.Enum, "Meals per day?", "dinner only",
                        ["dinner only", "lunch and dinner", "all three"]),
                    new("effort", BlueprintSlotType.Enum, "Cooking effort?", "quick",
                        ["quick", "medium", "ambitious"]),
                    Time("17:00"),
                    Day("sunday"),
                    deliver
                ],
                skills: [], tags: ["weekly", "food"]),

            new("learn-daily", "Daily learning drip", "daily",
                description:
                    "One bite-sized lesson a day on a topic you want to learn, building progressively over " +
                    "time.",
                scheduleTemplate: "{minute} {hour} * * {dow}", scheduleHuman: "weekdays at 08:30",
                promptTemplate:
                    "Teach the user one bite-sized lesson about: {topic}. Build on earlier lessons so it " +
                    "progresses rather than repeating. Keep it to a couple of short paragraphs with one " +
                    "concrete example, and end with a single question to check understanding.",
                slots:
                [
                    new("topic", BlueprintSlotType.Text, "Learn about…", "Spanish vocabulary"),
                    Time("08:30"),
                    Repeat("weekdays"),
                    deliver
                ],
                skills: [], tags: ["learning", "daily"]),

            new("gratitude-journal", "Gratitude & reflection prompt", "general",
                description: "A gentle evening prompt to reflect on the day and note what went well.",
                scheduleTemplate: "{minute} {hour} * * {dow}", scheduleHuman: "everyday at 21:30",
                promptTemplate:
                    "Send the user a short, warm reflection prompt for the end of the day — invite them to " +
                    "note one thing that went well, one thing they are grateful for, and one small win. If " +
                    "they reply, acknowledge it kindly. One message.",
                slots: [Time("21:30"), Repeat("everyday"), deliver],
                skills: [], tags: ["wellbeing", "reflection"]),

            new("on-this-day", "On-this-day discovery", "daily",
                description: "A daily dose of curiosity: a notable historical event, fact, or word for the day.",
                scheduleTemplate: "{minute} {hour} * * *", scheduleHuman: "daily at 07:30",
                promptTemplate:
                    "Give the user one interesting '{flavor}' item for today — keep it short, surprising, and " +
                    "genuinely interesting. One or two sentences, no filler.",
                slots:
                [
                    new("flavor", BlueprintSlotType.Enum, "What kind?", "on this day in history",
                        ["on this day in history", "word of the day", "science fact", "quote of the day"]),
                    Time("07:30"),
                    deliver
                ],
                skills: [], tags: ["daily", "curiosity"])
        ];
    }
}
