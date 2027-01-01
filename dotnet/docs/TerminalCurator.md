# Skill curator in the terminal

Use `/curator` at the idle prompt of a private local chat, or `hermes-dotnet curator` in a shell. Both work on the selected profile with the Skills toolset enabled. Reports and reviews run locally. They never call a model, run a skill or change the current conversation.

## Inspect the library

```sh
hermes-dotnet curator status
hermes-dotnet curator run --dry-run
hermes-dotnet curator list-archived --json
```

| Private chat | Shell action | Result |
| --- | --- | --- |
| `/curator` or `/curator status` | `status` | Show the pause state, pin count, recommendations and archive count. |
| `/curator run` | `run` | Show activity and protection reasons for each skill. |
| `/curator run --dry-run` or `/curator dry-run` | `run --dry-run` or `dry-run` | Show the same deterministic report. |
| `/curator list-archived` | `list-archived` | List full archive IDs, original names, dates and any restore blockers. |

Add `--json` to a read-only shell action for machine-readable results. Check `complete` and `issues` before relying on counts. An incomplete inspection can hide entries. Treat the report as private because it contains skill names and activity dates. The report omits instructions and resource contents.

A known agent-created guide becomes stale after 14 days of inactivity and eligible for archive review after 30. A recommendation alone changes nothing. Pins, packaged guides and their overrides, [bundle members](TerminalBundles.md), protected guides and insufficient evidence can block changes. The curator checks the whole library and can refuse to act when a record, linked path or package cannot be validated.

Keep supporting material in the skill’s recognized resource directories. For example, `references/notes.md` moves with `SKILL.md`. A loose `notes.md` at the package root can prevent inspection.

## Decide on one change

The same actions work in the shell after `hermes-dotnet curator`. Replace `reports/digest` with an exact skill name or `category/name` shown by the report.

| Private chat | Effect after approval |
| --- | --- |
| `/curator pause` | Prevent new archives in this profile. Inspection and reviewed restore remain available. |
| `/curator resume` | Allow archive reviews again. No scheduled job begins. |
| `/curator pin reports/digest` | Protect this eligible guide from curator archiving. |
| `/curator unpin reports/digest` | Remove this curator pin. Other protections remain. |
| `/curator archive reports/digest` | Move the entire eligible guide and its resources out of the active skill library. |
| `/curator restore ARCHIVE_ID` | Use the full ID from `list-archived`. Restore the original category without overwriting existing files. The restore date counts toward future activity. |
| `/curator recover` | Settle an interrupted move only when the stored receipt matches the observed state. |

Review the profile, operation and exact paths. Moves show file sizes and fingerprints for the entire package. Type `y` or `yes` after the preview for this action only. Enter or `n` declines. The shell reports a declined change with a nonzero exit code. Even `--yes` requires a fresh decision. If the library changes during review, inspect it again.

The curator pause is independent of [dispatch pause](TerminalPause.md). A curator pin affects archive eligibility and leaves a guide editable. These actions have no background consolidation, bulk prune, purge or automatic rollback.

## Interrupted moves and input boundaries

A pending receipt blocks further changes. Use `status` first. If recovery is available, inspect the proposed outcome. Approval records a completed move or clears an unused receipt. Recovery never repeats a move. Ambiguous or damaged records stay blocked.

Type controls directly. Pending files, drafts and queue entries remain separate. The terminal refuses curator commands in shared chats, gateway or local-model sessions, during a response, via steering or queue submission, and in unattended or redirected chat input. Shell changes require an interactive terminal. In terminals with bracketed paste, pasted commands and pasted answers cannot authorize a change. Plain terminals cannot distinguish a paste from typing, so avoid pasting decisions there.

Retry, rewind and skill shortcuts cannot forward a standalone `/curator` command as an ordinary question. To discuss a command, include it in a sentence.
