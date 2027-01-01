# Inspect a linked Git worktree in the terminal

Start from the linked checkout itself. Use a private local chat with project file access and local terminal output.

```sh
hermes-dotnet chat --workspace /path/to/linked-checkout --read-only
```

```text
/diff --stat
/diff staged "docs/Start here.md"
/diff all -- src
/diff session --stat
```

For a linked checkout, each Git preview opens an `inspect_worktree` question. Verify the selected checkout, its worktree metadata directory and the shared Git directory. Before this question Hermes checks the small files that connect these locations. Approval permits reading the index, configuration, references, exclude rules and objects needed for this preview. A refusal stops the operation. `--yes` cannot answer the question. A changed route invalidates the review.

Ordinary repositories with a local `.git` directory need no extra worktree approval. `/diff session` uses retained edits from this live chat and requires no Git metadata. Use `/checkpoint-diff ID PATH` to inspect an individual saved edit.

Wait for the current response to finish before invoking `/diff`. The command needs private terminal output and a local project with file access. It cannot inspect a connected gateway, standalone GGUF chat, SSH target or Docker workspace. It makes no model request and never runs Git or repository hooks.

See [Git scopes, filters and limits](GitChanges.md) for untracked files, ignore rules and the supported repository layouts.
