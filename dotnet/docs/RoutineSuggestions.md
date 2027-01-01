# Routine suggestions

A suggestion is a private draft. It has no scheduled run, and the scheduler cannot pick it up. The desktop and interactive terminal share the same list within a profile. **Accepting a suggestion creates a real [routine](Routines.md).** Future runs can incur provider charges.

## Review a proposal

Use `/suggestions` or `/suggest` in a private local chat. These commands do not post operator decisions to the conversation.

| Command | Effect |
| --- | --- |
| `/suggestions` | List pending proposals, oldest first. |
| `/suggestions catalog` | Review the request to add starter proposals. Loading the catalog requires no model request. |
| `/suggestions from-chat` | Review an eligible excerpt and the model destination before sending it for evaluation. This request can incur a charge. Saving the resulting proposal requires a second decision. |
| `/suggestions accept 1` | Review the first displayed proposal and confirm whether to schedule it. |
| `/suggestions dismiss 1` | Confirm dismissal of that proposal and suppress another offer with the same key. |
| `/suggestions clear` | Confirm removal of accepted suggestion receipts. This keeps all jobs, run history, pending items and dismissals. |

You can substitute an exact suggestion ID or a unique full title for a number. Title matching ignores case. If the list changes while you are reviewing it, refresh the list and check the item again. A suggestion ID and the routine ID returned after acceptance identify different records.

Check the entire prompt, provider, access to files, destination, time zone and upcoming times. **A local report can still send the prompt, selected file excerpts and private profile context to the configured model provider.** Only a usage-based proposal may request a specific workspace. Suggestions cannot select an external report destination. You can dismiss an unavailable or unsafe proposal.

A direct `/blueprint` review skips the pending list and may use a separately configured destination after you confirm the recipient. Direct blueprints have no project workspace.

## Timing and recovery

The preview freezes the time zone, including the current local zone if none was specified. It shows up to three upcoming nominal times, respecting repeat limits. A relative reminder such as `in 30m` counts from the preview. If its first time passes before confirmation, review the schedule again. Jitter, polling and time spent offline can affect when the routine runs.

The scheduler writes the job and acceptance receipt together in one SQLite transaction. If a client closes during approval, reopen the same profile and check `/suggestions` and `hermes-dotnet routines list`. An uncommitted proposal remains pending. A confirmed proposal leaves the list and has a single routine ID. A retry of that decision cannot recreate a deleted routine. Review existing jobs before starting a new blueprint or offering a cleared suggestion again.

## What stays in the profile

The profile's `routines.db` stores at most five pending drafts, including their prompts and any approved workspace paths. Treat this file as private. Duplicate keys are suppressed across all sources. A decision removes the draft from the suggestion record and keeps a compact receipt with hashed identifiers. An accepted job retains its own prompt. The 100 most recent decisions share a history limit. A key can be offered again after its receipt expires or an accepted receipt is explicitly cleared.

Native [profile backups](Backup.md) omit pending drafts and suggestion receipts, including suppression history. Approved jobs follow the usual backup rules and are restored paused without workspace or external delivery. Inspect restored jobs before loading starter proposals again.
