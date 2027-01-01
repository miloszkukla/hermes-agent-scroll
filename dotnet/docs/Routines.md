# Routines

A routine gives Hermes a prompt to run once or on a schedule. Each run opens a fresh chat using the selected profile's model. **Running a routine can incur provider charges.** Start paused if you want to check its settings before it runs.

Open **Routines** in the desktop app or use the [CLI](CLI.md). The desktop runs the scheduler while the profile is open. The CLI accepts both `routines` and `cron`.

```sh
hermes-dotnet routines create --name "Weekly review" \
  --prompt "Summarize this week's goals and open questions." \
  --schedule "0 9 * * 1" --zone Europe/Warsaw --repeat 4 --paused
hermes-dotnet routines list
```

Replace `ID` below with the ID from the list. Use the same profile for each command.

```sh
hermes-dotnet routines get ID
hermes-dotnet routines update ID --jitter-seconds 90 --skip-missed
hermes-dotnet routines resume ID
hermes-dotnet routines run ID --prompt "Include risks for this review."
hermes-dotnet routines history ID
hermes-dotnet routines pause ID
```

Use `hermes-dotnet routines watch` to keep the scheduler running without the desktop. Use `hermes-dotnet routines tick` to scan once and wait for the runs it starts. Neither command installs a background service. A paused or completed job cannot run manually. `routines cancel ID` requests cancellation of an active run, including one owned by another local Hermes process. `routines delete ID` removes the routine and its run history. The resulting chats are separate.

## Templates and suggestions

Open [Templates on desktop](Desktop.md#schedule-a-routine-from-a-template) or use [`/blueprint` in terminal chat](TerminalTemplates.md). Both clients offer the same [16 templates](BlueprintCatalog.md). Seven can run without extra services. The remaining forms explain their requirements. Template schedules use your local time zone, skip missed runs and repeat until paused or deleted. Review the local inbox or exact external address, model, prompt and upcoming times before creating one.

The four [starter suggestions](RoutineSuggestions.md) are separate from the templates. `/suggest catalog` lets you save them for later. The daily greeting uses the catalog’s no-data fallback. Connected mail, calendar and task history are unavailable for the other three starters. `/suggest from-chat` can [evaluate a recent file report](RepeatTask.md) with two separate reviews for sharing and saving. Accepting a proposal is a separate scheduling decision.

## Routine inbox

Open **Routine inbox** on this device or use `/inbox` in the desktop app. The inbox shows finished results for the current profile in order of completion, newest first. Opening a result in the desktop app marks it read. Choose **Open chat** to continue its conversation when available. Opening the inbox never starts a routine, repeats a delivery or sends a prompt.

```sh
hermes-dotnet routines inbox
hermes-dotnet routines inbox --unread --limit 20
hermes-dotnet routines inbox --routine ID --status failed
hermes-dotnet routines inbox --query "weekly" --offset 20 --limit 20
hermes-dotnet routines inbox RUN_ID
hermes-dotnet routines read RUN_ID
hermes-dotnet routines unread RUN_ID
hermes-dotnet routines read --all --routine ID
```

Use the **run ID** from the inbox to inspect or mark a result. The **routine ID** identifies the schedule and filters a group of results. Omit `--routine ID` from `read --all` to mark the whole profile read. Desktop and CLI share read flags. The CLI keeps read state unchanged when listing or inspecting items. The unread count covers the entire current profile, including results outside a filtered view.

Lists show up to 640 characters per result. Use `inbox RUN_ID` for the full saved result. Search matches literal text in the original routine name, output and error, including text beyond the preview. Search ignores case and accepts up to 256 characters. Use `--limit` from 1 to 200 and a nonnegative `--offset` to page through results. The default page size is 100.

Manual and scheduled runs can produce inbox items. Successful responses with text, failures, cancellations and interruptions arrive unread. Running attempts, missed slots, empty answers and silent responses stay in `routines history ID`. A failed report that produced no answer still creates a failure notice. Marking a result read does not acknowledge receipt by an external recipient.

When a run created a chat, the host records that chat's ID before sending the prompt. A link is offered only for a matching, available chat in the selected profile. Neither titles nor text inside a result can create a link. Runs that failed before chat creation can still have a report. Deleting a routine removes its inbox items and run history. Deleting or archiving a chat can make its link unavailable while leaving the result intact.

The first launch with an older native database adds eligible historical results as read. Earlier runs have no recorded chat IDs, so their links remain empty. Name changes apply to future runs. The inbox does not import the separate HTTP job store or jobs from another profile.

The [API service](Server.md#scheduled-jobs) keeps its own inbox for jobs submitted through HTTP. Gateway clients without workspace access can share that inbox and its read flags. Each API link must match both the job's saved session ID and the session registry's original run ID.

## Choose a schedule

| Input | Meaning |
| --- | --- |
| `in 30m` | One reminder 30 minutes from now |
| `2031-05-01T14:00:00Z` | One reminder at this UTC instant |
| `2031-05-01T14:00:00` | One reminder at 14:00 in the selected zone |
| `30m`, `every 2h`, `every day` | Repeat after an elapsed duration, measured from completion |
| `weekdays at 9am`, `every Monday and Friday 16:15` | Repeat at a local wall-clock time |
| `0 9 * * 1-5` | Monday to Friday at 09:00 |
| `0 9 * * 1-5 30` | The same days at 09:00:30, with seconds last |
| `@hourly`, `@daily`, `@weekly`, `@monthly`, `@yearly` | Calendar shortcuts |

Use whole minutes, hours or days for elapsed durations. Calendar schedules accept a time zone such as `Europe/Warsaw` through `--zone`. Without a pin, the host uses its local zone. A fixed hour follows daylight saving changes and fires once during a repeated hour. Elapsed intervals keep their duration across clock changes. For cron expressions with both a restricted day of month and a restricted weekday, either field can match.

## Repeats and manual runs

- One-shots have one scheduled attempt. Recurring jobs run indefinitely unless limited by `--repeat N`. The CLI accepts `once`, `forever` or a whole number. A zero or negative number removes the recurring limit.
- Each scheduled dispatch spends one attempt, even if it fails or is cancelled. Skipped slots spend none. Changing a recurring schedule or zone preserves attempts already spent. Changing a one-shot to a recurring job clears its automatic limit unless you explicitly supply `--repeat`.
- `routines run ID` executes immediately. Before the due time, it leaves the scheduled slot and repeat budget in place. At or after the due time it consumes that slot. A manual run bypasses jitter. Its optional `--prompt` adds context for this attempt only. The chat and result can retain that context.
- To rearm a finished or expired one-shot, use `routines resume ID --schedule "in 30m"` or `routines resume ID --run-now`. Both reset the one-shot counter and preserve the history. The latter makes the job due now. An active scheduler or the next `tick` dispatches it.
- Ordinary resume keeps an overdue recurring slot so the next scan can account for the gap. A one-shot older than two minutes needs a new time when resuming.

## Missed runs

Scheduled times have a tolerance of half the period, bounded to two minutes through two hours. One-shots have two minutes. A cron-specific `--grace N` sets a window in minutes from 0 to 1440. Even zero retains the two-minute allowance for ordinary scheduler delay.

When a job is later than that window, the scheduler applies the first matching rule.

1. `--catch-up` runs once and `--skip-missed` skips the gap. These explicit choices override inherited settings.
2. One-shots and jobs with explicit grace skip the missed slot.
3. Other recurring jobs follow the profile's `catchUpMissed` setting in `settings.json`, enabled by default.

A catch-up combines all overdue slots into one attempt. A single **Missed** history entry counts the other slots, or all slots when skipped. Counting stops at 1,000 slots and the entry flags this limit. A one-shot that came due during a database outage observed by the running scheduler gets one chance on recovery.

Use `--jitter-seconds N` on a cron schedule to spread starts over up to 3,600 seconds. The offset is stable for a given job and nominal slot across restarts. It leaves at least one minute inside the grace window. History and the next-run display retain the nominal scheduled time. Zero removes jitter.

## Storage and recovery

The native scheduler keeps prompts, schedules and results in `profiles/<profile>/routines.db` under the native data root. A shared SQLite transaction records a claim and advances the slot before Hermes calls the model. A local file lock distinguishes a live owner from an interrupted process. Two local schedulers can share a profile. Each scheduler runs up to four callbacks concurrently.

If a completed callback encounters a temporary storage or lock error, the owner keeps its claim while it retries the result transaction up to three times. It keeps the original completion time and checks for cancellation before saving. No retry calls the agent or sends a report. A persistent failure leaves the run for interruption recovery.

When a saved schedule or time zone becomes unavailable, the scheduler pauses the job and records one failure. The original slot and repeat budget remain available for repair. Edit the schedule or zone and review the next time before resuming. Unreadable definitions are skipped and reported as a scheduler health error. Other jobs can still run.

After an unexpected exit, the next scheduler marks an abandoned attempt **Interrupted**. Scheduled attempts pause for review because effects may already have occurred. Inspect history before resuming or rearming. An early manual attempt leaves its future scheduled slot intact. Keep the profile on a local disk and protect the directory as private data.

Unattended turns cannot display approval dialogs. A workspace must exist when the job runs. Access requiring interactive approval falls back to read-only. An HTTP server uses a separate chat-only job store, described in [Server](Server.md). The native scheduler sends agent prompts to the configured provider. It does not import Python cron jobs automatically, run attached shell scripts or register remote dispatch providers.

## Deliver a report

Results stay local by default. To send a report, [configure a named recipient](Messaging.md#scheduled-reports) and review the exact account and chat. The desktop editor shows **Deliver report** when recipients are available. The CLI supports the same operation.

```sh
hermes-dotnet routines destinations
hermes-dotnet routines update ID --deliver weekly
hermes-dotnet routines update ID --local-only
```

Only the operator can configure or run a routine with external delivery. Model tools cannot manage these routines. Scheduled and manual runs can send information from the chosen workspace to the approved recipient. The model receives no private agent memory or automatically loaded project instructions for these reports. Treat the prompt, attachments and project files as potentially shared.

The reply `[SILENT]` suppresses delivery. Common variants include `NO_REPLY` on its own first or last line. An empty answer fails the run. Check the recipient and the local chat before repeating an unconfirmed delivery. Later scheduled occurrences run independently.

## Verify locally

The test suite uses a controllable clock, temporary databases and offline callbacks. It checks read state across hosts, recovery after a failed result write, migration from earlier databases and rejection of stale or malformed chat links. Separate CLI processes were also tested with a loopback model fixture, including a silent reply and a result longer than the list preview.

```sh
dotnet test tests/Hermes.Routines.Tests/Hermes.Routines.Tests.csproj -m:1
dotnet test tests/Hermes.Server.Tests/Hermes.Server.Tests.csproj -m:1
```
