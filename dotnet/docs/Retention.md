# Private chat retention

Automatic deletion starts **off** for each native profile. You can inspect the policy, review a change and turn it off again in a private local chat with `/autoprune`. The [terminal guide](TerminalRetention.md) covers the shell command, aliases and JSON status report.

| Choice | What you authorize |
| --- | --- |
| On | Permanent deletion of eligible private chats archived after this approval. Both their archive and their most recent activity must be at least 90 full days old. Enabling again starts a fresh window. |
| Off | Keep your chats and stop low-disk reminders. This cannot recover a previous deletion. |
| Later | Snooze low-disk reminders for seven days. An enabled deletion policy stays enabled. |

The routines database can briefly change its SQLite sidecar files as the desktop starts. Hermes can retry that initial preview twice if the profile and all principal database files still match. Any rollback journal or replaced database blocks the preview. Neither saving a decision nor deleting chats uses this retry.

Read the full review before confirming. The review applies once, to this profile and the exact choice you inspected. An older review cannot overwrite another client's decision. Opening status, declining a review and saving a choice never delete any chats.

**There is no undo.** Deletion includes the conversation, stored messages, inline attachments, route and usage records. It leaves external workspace files and backups alone. Make a separate backup before relying on automatic deletion. An exported backup does not transfer permission to delete chats.

## Which chats are protected

Only a newly created private, interactive chat with a recorded local origin can qualify. It needs a separate explicit local archive action after activation. Restoring and archiving it again starts the archive clock over. Automatic archive operations do not qualify. A title, a profile name or a folder path alone never establishes ownership.

Hermes keeps chats that are open, pinned, selected, unfinished, in use or part of a branch. It also keeps chats with draft text, saved attachments, queued inputs, tool calls, worker records, side work, [mixture requests](MixtureReceipts.md) or their original questions, pending reviews, goals or loops. Opening an archived chat in the desktop app or leaving the saved selection restarts its 90 days of inactivity without reordering history. Listing chats, checking the policy or exporting history does not count as a visit. Editing a draft and clearing it still counts as activity. A successful local attachment save or removal counts too. An empty lookup does not refresh the clock.

A linked routine result, board dispatch, messaging route or history, API session, HTTP turn or named API conversation protects its chat. A stored outbound A2A exchange has an opaque owner tied to historical peer settings. If Hermes cannot rule out a link, it holds the profile's maintenance pass.

## When a check can run

Hermes checks at most once when a private client starts. Both clients report the result of a reserved pass. A low-disk reminder appears as a passive button or one line of text. It never turns deletion on.

- **Desktop** checks at application entry, before the window accepts input or shortcuts. Only the default launch or a launch selecting `--home` and/or `--profile` qualifies. An explicit `--session`, `--new`, `--workspace` or `--model` skips the check. Switching profiles inside the app also skips it.
- **Terminal** checks at the start of an attended private interactive chat with the protected editor, no initial question and no resume target. The only allowed options are `--home`, `--profile` and `--interactive`. A redirected terminal, script, one-shot prompt or explicit startup target skips the check.

All other launches skip maintenance. There is no public cleanup command, remote control, model tool or background timer that runs a pass. Changing your decision during a chat cannot start another check.

A maintenance pass needs exclusive ownership of the native profile. It reserves a 24-hour window before deleting anything. Cancellation, a partial pass or a crash cannot trigger another attempt during that window. It considers at most 100 of the oldest eligible records in one pass. Each candidate must still match its original archive, activity, profile, approval and revision at the point of deletion.

Changing to On requires all other clients using the same profile to close. Pausing dispatch blocks activation and maintenance. You can still choose Off while another client is open or a secondary ledger is unavailable. An active API, a busy conversation, an uncertain owner, a missing or replaced ledger or an inconsistent clock can prevent cleanup. Keep the profile's lock files intact. Removing a lock file can invalidate the saved proof.

## Status and space estimates

Low space means less than 2 GiB free, or less than 10% free with less than 20 GiB remaining. A low-space reminder is appropriate only while the policy is undecided and the snooze has expired. Low space never shortens the waiting period or turns on deletion.

Status reports the saved choice and, where available, database size and free space. A bounded estimate considers the first 100 eligible conversation records and checks one additional record to report truncation. It omits protected chats and counts stored message payload bytes. This is an estimate of data that could be removed. SQLite can reuse pages without returning any space to the operating system. If ownership cannot be checked, the estimate is unavailable. Before activation there are no eligible future archives to estimate.

## Compatibility and safeguards

Older native databases remain usable with automatic deletion unavailable. Only a fresh database with native schema version 3 and a matching physical ownership record can authorize it. A copied database, an imported conversation, a restored backup or a settings edit cannot supply the original consent.

A profile registration covers the lifetime of every native host. A second registration in the conversation database also covers direct store clients. The application holds an independent draft lock during writes and during a check, plus an individual chat claim during deletion. The primary writer validates the exact saved policy and chat revision in one transaction. Other native ledgers are checked under separate writer reservations. A previously observed ledger must still have its original physical identity. Missing optional databases remain absent during a check. Unknown database layouts, links and orphan journals hold the pass.

This implementation follows the [pinned upstream low-disk advisor](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/prune_advisor.py) for the choices and reminder thresholds. Native eligibility is deliberately narrower. It does not infer a chat's end from inactivity, sweep older lineages, vacuum the database or prune an original Python profile.
