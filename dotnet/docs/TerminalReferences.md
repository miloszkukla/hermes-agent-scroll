# Review workspace files in the terminal

Start a [private local chat](CLI.md) with a selected folder. This example keeps model tools disabled.

```sh
hermes-dotnet chat --workspace ./project --chat-only
```

At the `you ›` prompt, type a question with one or more paths relative to that folder.

```text
Explain @file:src/Parser.cs:30-48
Compare @file:"release notes.md":2-6 with @file:CHANGELOG.md
List the documentation in @folder:docs/
```

File references include UTF-8 text. Line numbers start at 1 and both ends of a range are included. Folder references list visible names and sizes. Use `@folder:.` for the workspace root. To discuss the syntax literally, type `\@file:example.md`. See [workspace references](WorkspaceReferences.md) for path restrictions, size limits and privacy considerations.

## Choose a local folder

- Use `--workspace DIR` or `--project ID` when starting a chat. A project with several folders may need `--folder DIR` or `--label NAME`.
- Type `/workspace` to see the current folder. Use `/workspace DIR` or `/project ID [DIR]` to start a fresh draft there. Staged attachments and skills stay with their [original conversation](TerminalSessions.md#drafts-queues-and-paste).
- A resumed chat keeps its saved workspace. `/new` keeps the current folder. Ask and read-only modes can use a workspace saved in profile settings. Their implicit current-directory fallback alone does not enable references. For chat-only mode, choose a workspace explicitly or resume a chat with one.
- Paths always refer to the **local workspace**, including when the terminal tool uses Docker or SSH.

## Complete a path

In the interactive editor, type `@file:src/`, `@folder:doc` or a short name such as `@parser`. Press **Tab** to insert a match. Keep pressing Tab to cycle, or use **Shift+Tab** to go back. The editor adds quotes to paths containing spaces. A line range goes after the closing quote. A bare name only becomes a reference after completion.

Path completion is available in ordinary messages. Slash commands keep their own completion. In a plain terminal such as `TERM=dumb`, type the full reference yourself.

## Approve a snapshot

Read the destination, local workspace and complete proposed message in the terminal. The preview includes any staged skill text, your question and the selected excerpts or listing. Ordinary `/attach` files are separate. Check those files before staging them.

Wait for `Allow once?` and type `y` or `yes` to send this snapshot once. Hermes discards queued keystrokes before asking. `--yes` cannot approve a selection. The selected text stays fixed if the file changes before you answer. The chat transcript keeps the approved excerpts. The terminal scrollback can contain previews even if you decline.

If you decline, the editor restores the original question. Edit it and press Enter to prepare a new preview, or clear the line with Esc. A plain terminal keeps the unsent line in memory. Type `/draft` to review it again or `/draft discard` to drop it before changing chats or folders. Selecting a model, entering a replacement or leaving the client clears this pending draft. Declining a selection leaves staged files and skills ready for your next message.

Use `/retry` to repeat the last saved user prompt in a branch. If it contains a workspace snapshot, Hermes shows the saved copy for approval before creating a branch. Retry uses the saved text even when the original files have changed or disappeared. Declining leaves the current chat in place. To send current contents, type the reference as a new message.

## What stays literal

Hermes expands only references you type into private local chat. You can also type a reference in the question after a skill shortcut such as `/check-build Inspect @file:build.md`. The loaded guide itself cannot select files.

Command-line questions, `--query-file`, redirected input including `--interactive`, unattended prompts, gateway chat and steering notes keep reference syntax literal. An earlier literal message also stays literal on retry. Approvals require an interactive terminal with local diagnostics. A redirected retry of a saved snapshot is refused.

Run the offline tests with `dotnet test tests/Hermes.Cli.Tests --filter FullyQualifiedName~TerminalReferenceTests`.
