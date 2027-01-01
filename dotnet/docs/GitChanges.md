# Review local changes

Use `/diff` in a private desktop or terminal chat to inspect the selected project. Choose the root of a local Git repository and enable project file access. This command runs on the operator's machine. It makes no model request, changes no files and needs no terminal permission. Chat-only access, disabled file tools, SSH and Docker workspaces are unsupported.

```text
/diff
/diff staged --stat
/diff all "src/New File.cs" tests
/diff working -- --cached
/diff session --stat
```

| Scope | Comparison |
| --- | --- |
| `working` (default) | Index to working tree, including eligible untracked files |
| `staged` | HEAD to index. Before the first commit the starting tree is empty |
| `all` | HEAD to working tree, including eligible untracked files |
| `session` | Retained file checkpoints in this live conversation. Git is unnecessary |

`--stat` limits the display to names, counts and change types. Use up to 32 literal project-relative paths. A Git directory filter includes its descendants. Session filters match individual checkpoint paths exactly. Quote spaces with single or double quotes. Put `--` before names like `all`, `stat` or `--cached`. Wildcards have no special meaning. The terminal also keeps `/checkpoint-diff` for inspecting a particular saved version.

## What the preview can show

The managed reader understands SHA-1 and SHA-256 repositories, ordinary version 2–4 indexes, detached HEADs, loose and packed references, loose objects and version 2 pack indexes. It reconstructs both offset and reference deltas locally and verifies requested object IDs. Git itself is only needed to generate the automated test fixtures.

Untracked discovery reads the repository's `.git/info/exclude` and nested `.gitignore` files. It applies the last matching rule, honors negation and skips excluded directories. It never consults global Git settings, user exclude files outside the project or inherited Git environment overrides. A local configuration include or custom external exclude file disables untracked discovery. If a local rule file is unsafe, unreadable or unsupported, the affected listing is omitted. If an observed ignore file changes before completion, the reader discards the preview.

The reader compares stored and working bytes directly. It never launches a shell, Git, a pager, hooks, filters, diff drivers, credential helpers or a network fetch. File transformations, attributes, global ignores, rename detection and user-specific Git settings can produce differences from a separately configured Git client. A rename can appear as a deletion and an addition. A staged deletion followed by recreating the same untracked path can also produce two entries. Use Git itself for authoritative staging or patch creation.

## Linked worktrees

Select the linked checkout itself as the project root. Each Git preview, including `/diff staged --stat`, asks you to review the selected checkout, its private Git directory and the shared Git directory. Approve only if you recognize all three paths. Declining stops the preview. An ordinary repository with its own `.git` directory needs no additional review.

Before asking, the [worktree reader](../src/Hermes.Tools/GitWorktree.cs) checks path identities and reads only three routing files. Each must be an ordinary UTF-8 file of at most 8 KiB.

| File | Expected destination |
| --- | --- |
| Selected checkout's `.git` | `gitdir: ` followed by the primary repository's `.git/worktrees/<id>` directory |
| `.git/worktrees/<id>/commondir` | Shared `.git` directory, usually written as `../..` |
| `.git/worktrees/<id>/gitdir` | The selected checkout's original `.git` file |

After approval, the reader uses this worktree's `HEAD`, index and optional `config.worktree` when enabled. Objects, refs, packed refs, configuration and `info/exclude` come from the shared Git directory. Working files and local ignore rules come only from the selected checkout. The reader checks the routing bytes and directory and file identities again before and after inspection. If a location changed, select the current checkout and review it again.

The [worktree tests](../tests/Hermes.Tools.Tests/GitWorktreeTests.cs) cover absolute and relative Git pointers. Relative paths may begin with `..` steps. All three locations must be on the same volume, on a fixed drive on Windows. The [safety tests](../tests/Hermes.Tools.Tests/GitWorktreeSafetyTests.cs) cover rejected layouts including broken backlinks, symlinks, hard-linked routing files and replaced directories. Bare repositories, custom `core.worktree` locations and arbitrary external Git directories are unsupported.

## Limits and privacy

- External object stores, reftable references, split or sparse indexes, merge conflicts and intent-to-add entries can prevent inspection. Missing objects are never fetched.
- Workspace restrictions cover current files and earlier revisions. The reader excludes the active profile tree, common credential names, SQLite files, links, special files and nested repositories during untracked discovery. It never shows a binary payload. It masks known credentials and recognizable secrets before selecting hunks. Arbitrary private text may remain visible. Review output before sharing it.
- The reader limits inspection to 15 seconds excluding your review time, a 128 MiB aggregate read and expansion budget, 65,536 directory entries, 1 MiB per previewed file, 256 changed files and 50 untracked additions. It bounds metadata, ignore rules and delta depth separately. The patch body is capped at about 128,000 characters. Very large edits can use a single replacement hunk with nonminimal counts.
- **Partial results** means the reader skipped data or could not establish an exact comparison. Narrow the request to a specific folder or file. An empty partial listing does not establish a clean tree. Retry after concurrent repository changes finish. Filesystem identity checks reduce races but cannot guarantee a single atomic snapshot of a changing checkout.

Checkpoint comparisons use the existing [workspace file tools](../src/Hermes.Tools/README.md) and their retention and verification rules.
