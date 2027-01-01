# Inspect and create local Git worktrees

Select the root of a local Git checkout. **List** shows Git registrations. **Audit** checks one checkout for changes. **New** proposes a second, locked checkout of the exact selected commit. These operations run locally under operator control. None is a model tool. Use [the change preview](GitChanges.md) to review file differences.

In an attended [private terminal](CLI.md), enable the Files toolset. Inspection accepts ReadOnly or Ask access. Creation requires Ask access and an active, unpaused host. Replace the example path with the selected checkout root.

```sh
hermes-dotnet worktree list --workspace /projects/sample
hermes-dotnet worktree audit main --workspace /projects/sample
hermes-dotnet worktree new review-1 --workspace /projects/sample
hermes-dotnet worktree audit linked/review-1 --workspace /projects/sample
```

In an idle private chat with a selected workspace, use `/worktree list`, `/worktree audit [ID]` or `/worktree new NAME`. The compatibility command `/worktree prune --dry-run` displays the registry only. It visits no sibling paths and leaves removal eligibility unknown.

In [Avalonia](Desktop.md#inspect-and-create-git-worktrees), **Git worktrees** is also available from the command center. `ls`, `show` and `status` open the list. `add` and `create` use the same review as `new`. For `prune`, `clean` or `gc`, include `--dry-run` or `-n`. No form deletes a checkout, unlocks a registration or prunes branches.

## Read the result

The main checkout has ID `main`. A linked checkout has an ID such as `linked/sample`. Use the exact ID returned by the list. An audit without an ID checks the selected checkout. A branch is shown only when HEAD is a verified local branch reference. A verified commit with no branch means detached HEAD. A lock records the presence of the Git administrative `locked` file. Its contents stay private. The lock does not make the checkout read-only.

| State | Meaning |
| --- | --- |
| Registered | Git metadata identifies another checkout. Hermes has not visited the reported path. |
| Verified | Hermes checked the selected checkout's route and actual commit, or verified a newly created checkout. This says nothing about pending edits. |
| Clean | The audit completed and found no changes under its local comparison rules. |
| Changed | At least one staged, unstaged or visible untracked path was found. |
| Missing | The approved registered location was absent when inspected. |
| Unknown | Evidence is incomplete, changing, unsafe or unsupported. Counts are unavailable. |

Opening a linked checkout starts with its local `.git` pointer. Hermes displays the prospective administrative and shared metadata paths before accessing either. Permission to inspect the shared registry covers local metadata, branch references, settings and objects. Listing does not follow registrations to their working directories. Auditing any other checkout needs a second decision for that checkout, even under the same project. Both absolute and unambiguous relative pointers are supported. Hermes verifies the backlink and common directory, and checks for changes across each approval.

The audit compares each committed path with the chosen checkout's own index, then compares that index with local files. It counts paths, so a rename can contribute a deletion and an addition. A staged edit later reverted in the working file contributes to both change counts. Local `.gitignore` files and `.git/info/exclude` guide the untracked scan. A registered nested checkout is never traversed by an audit of its parent. If visible, it counts as one untracked entry. File contents, lock reasons, remote URLs and credentials do not appear in reports.

A partial registry makes an audit inconclusive and prevents creation. Other limits include 64 linked registrations, a 128 MiB Git reader budget per inspection pass, 1 MiB per checked blob, bounded path and tree scans and 15-second processing budgets between operator reviews. Ambiguous registrations, a busy index, incomplete objects, conflicted or sparse indexes, private paths, links, unsupported filters or external ignore settings can prevent a complete result. A missing or unreadable repository can stop inspection outright. Hermes runs no Git executable, hook, filter, helper or external configuration. It never refreshes an index, writes a status cache, contacts a remote or infers whether a commit was pushed or merged. **No result authorizes cleanup.**

## Review a new checkout

Start from an ordinary checkout with a local `.git` directory and a verified HEAD. For a name such as `review-1`, inspect both proposed locations.

* `.worktrees/review-1` contains the new checkout.
* `.git/worktrees/review-1` contains its Git registration, index, detached HEAD, lock and creation receipt.

Use 1–40 ASCII letters, digits, periods, underscores or hyphens, beginning with a letter or digit. Reserved names, trailing periods, `.lock` suffixes, overlapping registrations, tracked destinations and existing destinations are refused. The new `.worktrees` directory may appear in `git status`. Hermes leaves ignore rules untouched.

The one-use approval includes the local base commit, paths, private staging locations, exact receipt and a manifest of file modes, object IDs and names. The checkout receives the committed bytes. Existing staged changes, uncommitted edits and untracked files remain in the original checkout. Hermes leaves the original HEAD, branches, indexes and session workspace unchanged. It copies no extra includes and installs no dependencies.

Creation accepts a bounded subset of repositories. It supports up to 1,024 ordinary UTF-8 files, 1 MiB each, 16 MiB combined and a 96,000-character manifest. It verifies object hashes and writes a standard version 2 index. Executable files retain their executable status on Unix. Binary content, suspected secrets, private names, hidden entries other than `.gitignore`, ambiguous paths, unsupported configuration, attributes, links, submodules and Git LFS pointers are refused. A declined or stale review cannot be reused.

## If creation stops

Hermes rechecks the approved state and live write access before publication. It writes the reviewed `hermes-creation.json` receipt in new private metadata before publishing either directory. The receipt includes the base commit, intended destinations, staging paths, file count, byte count and manifest digest. Publication uses two separate moves that refuse existing destinations. The pair is not an atomic transaction.

If interrupted, preserve both reviewed locations and any `.hermes-checkout-…` staging directories. A very early stop may leave only empty parent directories or incomplete metadata. Later stops can leave a locked registration before its checkout is in place. Compare the receipt and paths with the approval and check for human edits before deciding on recovery. Hermes never automatically removes, retries, repairs or unlocks these paths. No branch is created, deleted or pruned.

## Scope of the port

The pinned [upstream creation workflow](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/worktree_ops.py) can use a fetched base, create a branch, copy additional files and manage session-owned worktrees. This implementation uses only the local selected commit and a locked detached HEAD. The [upstream reclamation workflow](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/worktree_gc.py) can classify and reclaim worktrees and branches. The native audit reports local evidence only. It cannot determine reclaimability or remove worktrees.
