# Project planning in terminal chat

Open a private local project with `hermes-dotnet chat --workspace . --access ask`. Enter a task at the chat prompt.

```text
/plan Reduce cold startup time. Inspect src/App.cs and propose a reproducible measurement.
```

The planner can read and search project files. It cannot run commands, edit the project, call external tools or carry out its proposal. The selected model receives your task, a bounded excerpt of recent conversation text and the results of any requested reads. This can consume model tokens. Using `/plan` with no task asks the planner to infer one from the chat. An empty chat prompts you for a task locally.

## Review and save

- In **Ask** mode, review the complete Markdown and proposed destination. Answer `y` to create the displayed file under `.hermes/plans/`. A blank answer or refusal leaves a preview in the terminal. `--yes` cannot authorize this save.
- In **Read only** mode, planning produces a preview. Start with `hermes-dotnet chat --workspace . --read-only` to use this mode.
- If the model asks a question, issue `/plan` again with a more specific task. No plan is saved for a clarification.
- Press Ctrl+C to cancel. A changed project, conversation or provider can invalidate the review. Check the terminal result before assuming a file was created.

Planning in a fresh selected project opens a private chat for usage accounting. Planning does not append messages to the transcript or change the current task list. Use `/activity` to view that list.

## Input and availability

Use up to 16,000 characters of plain text. Name files by relative path. Resolve any pending `/draft`, attachments, skill instructions or [queued work](TerminalQueue.md) first. Planning requires file access in an interactive private local chat with an explicitly selected folder. It is unavailable in shared gateway conversations, managed GGUF chats, chat-only mode, and Docker or SSH workspaces.

Use the command at the interactive prompt after the current reply finishes. A command-line question such as `hermes-dotnet ask "/plan …"` is literal message text.
