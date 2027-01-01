# Worktrees in a local terminal

Use `hermes-dotnet worktree` in an attended terminal, or type `/worktree` at the idle prompt of a private local chat. Select the root of a local Git checkout with `--workspace DIR`, a saved workspace or the chat’s workspace selector. An implicit working directory is insufficient.

```sh
hermes-dotnet worktree list --workspace ./repo
hermes-dotnet worktree audit --workspace ./repo
hermes-dotnet worktree new review-1 --workspace ./repo
hermes-dotnet worktree audit linked/review-1 --workspace ./repo
hermes-dotnet worktree prune --dry-run --workspace ./repo
```

The corresponding chat commands use the selected workspace.

```
/worktree list
/worktree audit
/worktree new review-1
/worktree audit linked/review-1
/worktree prune --dry-run
```

## Inspect one checkout

- `list` shows the selected checkout, registration IDs, branches or detached commits and lock state. Omitting the action also lists. `Verified` means Hermes checked the selected checkout’s Git metadata. `Registered` means it read the registration without visiting that checkout.
- `audit` checks staged, unstaged and untracked paths in the selected checkout. To inspect another checkout, pass the exact listed ID, such as `main` or `linked/review-1`. `Clean` and `Changed` describe the local check only. Hermes makes no claim about pushes, merges or remote state.
- `Missing` means the registered path was absent when checked. An incomplete registry, a failed check or an `Unknown` result leaves local changes uncertain. Unknown counts are never treated as zero. A shell audit returns a nonzero exit code for a missing or unknown checkout.
- `prune --dry-run` shows **only the registry**. It skips sibling checkout visits and cannot determine removal eligibility. There is no prune, remove or unlock action. A missing path or a clean checkout does not establish that work is safe to discard.

Inspection needs the Files toolset and Ask or ReadOnly access. A linked checkout requires approval before reading its shared Git metadata. Visiting a different checkout requires another approval, even when it is below the selected repository. Review the exact paths each time.

## Create a locked, detached checkout

Use `new NAME` from the main checkout with Ask access, Files enabled and dispatch running. Choose a portable 1–40 character name beginning with an ASCII letter or digit. The remaining characters may also include hyphens, underscores and periods. A trailing period, a `.lock` suffix, reserved names and conflicting destinations are rejected.

Review the base commit, paths, staging locations, creation receipt and complete file list before answering `y` or `yes`. A blank answer declines. `--yes` never grants approval. The review applies once. A changed source, revoked permission or conflicting destination can stop creation.

- Hermes copies the committed files from local `HEAD` into `.worktrees/NAME` and records a locked, detached checkout under `.git/worktrees/NAME`. The metadata includes `hermes-creation.json`. Staged, unstaged and untracked changes stay in the original checkout.
- The existing branch, index, ignore rules and files stay in place. The new directory can appear in Git status. No chat switches automatically. Drafts, attachments and queued messages remain available.
- Creation supports a limited set of regular UTF-8 files, including executable modes, up to 1,024 files, 1 MiB per file and 16 MiB total. Additional limits apply to names, paths, registry size and manifest length. Unsupported layouts, links, submodules, filters or suspected credentials can block the operation.
- An interruption may leave staging directories or a partially published registration. Inspect the reviewed staging and final locations and the creation receipt before deciding how to proceed. Hermes never removes or automatically retries an interrupted checkout.

Worktree actions run locally without Git processes, network requests, hooks, project scripts, dependency installation or model calls. They require a private foreground terminal. Redirected streams, batch input, queued commands, connected sessions and editor requests cannot authorize these operations.
