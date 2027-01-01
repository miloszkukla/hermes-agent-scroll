# Review project instructions with `/init`

Open a private interactive [terminal chat](CLI.md) with an explicitly selected local folder.

```sh
hermes-dotnet chat --workspace ./project --access ask
```

At the chat prompt, type `/init` or add a short focus.

```text
/init Verify the build command, test layout and generated files to avoid editing.
```

## Two decisions

1. **Inspect the project.** Check the target `AGENTS.md`, selected model and provider endpoint. Review your notes and the existing file when present. Answering `y` allows the model to receive those instructions and to read and search the project. File contents may leave the device and provider charges may apply. Declining here sends nothing and makes no edit.
2. **Save the proposed instructions.** In Ask mode, check the diff and the complete proposed `AGENTS.md`. Verify all commands and claims. The model cannot run builds or tests. Only an explicit `y` or `yes` authorizes this save. Declining leaves a preview. An unchanged proposal needs no write decision.

Neither decision is granted by `--yes`. Start with `--read-only` for preview only. Hermes requires a successful project read or search before it offers any generated instructions. The command can create a private chat for usage accounting. It leaves the transcript and active task list unchanged.

## File boundaries

The only destination is `AGENTS.md` at the project root. On first save, Hermes appends a marked section or creates the file. On later saves, Hermes replaces the body between `<!-- hermes:init:start -->` and `<!-- hermes:init:end -->`. Keep human rules outside that section. The complete file must fit within 64 KiB.

Linked paths, ambiguous markers, unsafe content or a changed file can block the operation. Read the diagnostic, inspect the current file and start a fresh review. Start a new chat in this project with project instructions enabled to use the saved guidance. An existing chat can retain the earlier instructions until a context refresh.

Use at most 16,000 characters of plain text. Name files by relative path. Finish the current turn and resolve pending attachments, skills, `/draft` and [queued work](TerminalQueue.md) first. This command requires enabled project file access in Ask or Read only mode. It is unavailable in shared gateway conversations, managed GGUF chats, Docker or SSH workspaces, redirected scripts and chat-only mode.

Use [`/plan`](TerminalPlan.md) to draft a separate implementation plan. Use [`/review`](TerminalBackground.md) to check recent conversation evidence independently.
