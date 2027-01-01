# Review inactive skills

The local curator helps you find guides that have gone unused. It reads your profile on demand. It never asks a model, starts a shell, runs a script or starts a background task. Every pin, policy change, archive, restore and recovery requires individual confirmation.

## Inspect your profile

Use the [desktop curator](Desktop.md#review-inactive-skills) or the [terminal client](TerminalCurator.md) in the intended profile. The corresponding private chat command starts with `/curator`.

```sh
hermes-dotnet curator status
hermes-dotnet curator run --dry-run
hermes-dotnet curator list-archived
```

`run` and `dry-run` both produce read-only recommendations. These inspections leave usage counts unchanged.

| Recommendation | Meaning |
| --- | --- |
| Active | Fewer than 14 days since the latest known activity. |
| Stale | At least 14 days and fewer than 30 days. Review whether the guide is still useful. |
| Archive | At least 30 days. Check the current blockers before requesting a move. |
| Protected | A pin, owner, bundle reference or another protection excludes the guide. |

Age uses UTC and the newest valid creation, first-seen, use, view, edit, activity or curator restoration time. An unused guide starts from its creation time. A zero use count alone never qualifies a guide for archiving.

Only agent-created local guides with consistent usage records are eligible. The curator protects hand-taught, imported, Hub, packaged and unknown guides, local overrides of packaged guides, locked guides and guides referenced by skill bundles. Missing records, invalid counts and malformed or future timestamps cannot establish inactivity. Existing pins in the usage ledger remain protective.

## Keep or archive a guide

Use an exact guide name, optionally preceded by its category. For example, a guide in `skills/reports/digest/SKILL.md` is `reports/digest`.

```sh
hermes-dotnet curator pin reports/digest
hermes-dotnet curator unpin reports/digest
hermes-dotnet curator pause
hermes-dotnet curator resume
hermes-dotnet curator archive reports/digest
```

Pausing blocks new curator archives. Inspection and reviewed restore remain available. Resuming never moves a guide. Pins apply to this curator. Direct [skill edits and archive proposals](SkillProposals.md) have their own approval rules.

Before approving an archive, check the exact source, unique destination and whole package manifest. The review lists directories and files with byte sizes and SHA-256 fingerprints. The package moves together, including empty resource directories. The curator never overwrites an occupied destination or falls back to copying across filesystems.

The archive uses `curator/archives/ID` in the current profile. Copy the full ID from `list-archived` and use `hermes-dotnet curator restore ID`. The original category must still exist and be the same directory. A conflicting guide name, changed archive, new bundle reference or occupied target blocks restore. A successful restore restarts the inactivity clock.

## Storage and recovery

`skills/.usage.json` supplies activity and ownership. The curator leaves that telemetry untouched. It records pause state, operator pins and move receipts separately in `curator/policy.json`. Keep the policy and archive directories together. A missing policy inside an existing curator directory blocks changes. The standard profile backup excludes curator records and packages.

Each review belongs to one profile and can be used once. After confirmation the curator acquires the library lease and verifies the policy, usage, bundles, directory and file identities, package bytes and destination again. A stale decision requires fresh review. Earlier staged edits cannot recreate a guide that was moved away.

Before a move, the curator writes a pending receipt. After a successful move it verifies the destination before finalizing that receipt. If interrupted, inspect the profile again. When exactly one location contains the expected complete package, use `hermes-dotnet curator recover` to review the recorded outcome. Recovery only clears an unused receipt or records a completed move. It never replays the operation. Missing, duplicate, changed or conflicting evidence keeps changes blocked. Preserve both locations and the policy while investigating.

## Limits

The package rules match the reviewed skill editor. Each guide supports up to 64 ordinary UTF-8 files of at most 256 KiB apiece and 1 MiB total. Keep resources under `references/`, `templates/`, `scripts/` or `assets/`. Supported top-level documentation includes `README.md`, `CHANGELOG.md` and license files. For example, `references/notes.md` is supported and a loose `notes.md` at the package root blocks the scan. Links, binary content, hidden entries, unsupported files and suspected credentials can also block it.

![A desktop move review shows both paths and every file digest](images/curator-archive.png)

Inspection limits include 1,024 local guides, 8,192 inventory entries and a 32 MiB aggregate guide and package budget. Policy storage is capped at 1 MiB and 1,024 move receipts, including restores. A partial or unreadable scan cannot authorize a move.

The inactivity thresholds follow [main's curator](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/curator.py) and [usage tracking](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tools/skill_usage.py). Automatic pruning, model-directed consolidation, adoption and external skill directories are outside this local workflow.
