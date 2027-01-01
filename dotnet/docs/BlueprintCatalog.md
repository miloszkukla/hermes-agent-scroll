# Automation blueprints

A blueprint fills in the name, instructions, schedule and requested delivery for a [routine](Routines.md). Start with a template, change its fields, then check the resulting prompt, schedule, time zone and destination. Running a routine can incur provider charges. Browsing or rendering a blueprint makes no network requests and creates no job.

For example, this chat input describes a local reminder at 14:15 on weekdays.

```text
/blueprint custom-reminder what="Take a screen break" time=14:15 recurrence=weekdays deliver=local
```

The resulting prompt is `Remind the user: Take a screen break` and the cron expression is `15 14 * * 1-5`. The time zone comes from the routine. Use [the CLI guide](CLI.md) for the available commands and review steps.

## Built-in templates

Every row also accepts `deliver`. The final column lists skills explicitly attached by the source catalog. A blank entry leaves the skill list empty. Depending on the prompt, a useful run may still require access to mail, a calendar, the web or previous results.

| Key | Default timing | Other fields | Attached skill |
| --- | --- | --- | --- |
| `morning-brief` | Daily 08:00 | `time` | |
| `important-mail` | Every 30 minutes | `interval_min`, `criteria` | `email-inbox-triage` |
| `weekly-review` | Sunday 18:00 | `day`, `time` | `weekly-review-planning` |
| `workday-start` | Weekdays 09:00 | `time` | |
| `custom-reminder` | Daily 14:00 | `what`, `time`, `recurrence` | |
| `evening-winddown` | Daily 21:00 | `time` | |
| `news-digest` | Weekdays 18:00 | `topic`, `time`, `recurrence`, `count` | |
| `bill-renewal-watch` | Daily 10:00 | `what`, `time`, `recurrence` | |
| `price-watch` | Every 6 hours | `item`, `condition`, `interval_h` | `product-price-monitor` |
| `competitor-watch` | 09:00, choose a recurrence | `companies`, `categories`, `time`, `recurrence` | `competitor-news-monitor` |
| `habit-checkin` | Daily 20:00 | `habit`, `time`, `recurrence` | |
| `hydration-move` | Weekdays hourly from 09:00 through 17:00 | `interval_hours`, `start_hour`, `end_hour` | |
| `meal-plan` | Sunday 17:00 | `diet`, `meals`, `effort`, `time`, `day` | |
| `learn-daily` | Weekdays 08:30 | `topic`, `time`, `recurrence` | |
| `gratitude-journal` | Daily 21:30 | `time`, `recurrence` | |
| `on-this-day` | Daily 07:30 | `flavor`, `time` | |

**Choose a recurrence for `competitor-watch`.** The original template sets `recurrence=monday`, which falls outside its preset list. The catalog displays the source value for comparison and flags that field on validation. Set `recurrence=weekdays`, `everyday` or `weekends`. For Monday only, use a routine with `0 9 * * 1` and review its prerequisites separately.

The morning briefing keeps its original fallback. Without connected mail or a calendar, the prompt asks for a brief greeting with the date and weather and an offer to connect those sources. The evening template asks for a sign-off and tomorrow’s weather if the calendar is unavailable. These are instructions to the model. The host checks available tools, skills and destinations independently.

## Field rules

- Supply each field once. Omitted values take their template defaults. Empty or whitespace-only values and unknown fields fail validation. Use one line of up to 2,048 UTF-16 code units per value, without control or invisible formatting characters. Avoid credentials and sensitive URLs.
- Give `time` as `H:mm` or `HH:mm` in 24-hour time from `0:00` through `23:59`. Use `00:00` for midnight.
- The three case-insensitive `recurrence` presets map to cron day fields `*` (everyday), `1-5` (weekdays) and `0,6` (weekends). The separate `day` field takes exactly `sunday`, `monday`, `friday` or `saturday`.
- Strict choices match exactly. Mail intervals are 15, 30 or 60 minutes. Price checks run every 1, 3, 6, 12 or 24 hours. Hydration uses a 1, 2 or 3 hour step, starting at an hour from 7 to 10 and ending at or before an hour from 16 to 19. The digest offers 3, 5 or 8 bullets.
- `deliver` defaults to `origin` in the source data. The catalog’s destination suggestions are open-ended. A successful fill neither connects a channel nor authorizes delivery. Choose `local` for a local result and check the host's destination preview before saving.
- Free text is inserted once. For example, `topic="A {count} test"` keeps the braces even when `count=3`. In a chat command, quote values containing spaces. Within double quotes, escape a literal quote with `\"` and a literal backslash with `\\`.

## C# integration

```csharp
using Hermes.Routines;

var values = new Dictionary<string, string>
{
    ["what"] = "Take a screen break",
    ["time"] = "14:15",
    ["recurrence"] = "weekdays",
    ["deliver"] = "local"
};
var preview = BlueprintCatalog.Fill("custom-reminder", values);
Console.WriteLine(preview.Prompt);
Console.WriteLine(preview.RoutineSchedule);
```

`BlueprintCatalog.All` and `Find(key)` expose the read-only built-ins. `FormSchema` and `CatalogEntry` produce JSON for display. `Command` renders chat input and `DeepLink` formats the original `hermes://blueprint/` link without registering or opening it. The catalog includes only the 16 built-in entries. It does not import profile plugins.

`Prefill(key)` returns null for an unknown template or unusable defaults. Call `Fill` for full validation and use `BlueprintFillException.Slot` to highlight the relevant field. Review the resolved `Values`, `Prompt`, `Skills` and `Deliver` before passing them to the host. A source schedule of `*/60 * * * *` or `0 */24 * * *` stays in `Schedule` for compatibility. Use `RoutineSchedule` with the native scheduler, which expresses these as `0 * * * *` and `0 0 * * *` respectively. These mean the top of each hour and local midnight.

The template data and instructions come from [Hermes Agent’s pinned catalog](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/cron/blueprint_catalog.py), copyright © 2025 Nous Research, under the [MIT license](../LICENSE).
